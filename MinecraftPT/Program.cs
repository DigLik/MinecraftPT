using System.Diagnostics;
using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Engine.Configuration;
using MinecraftPT.Engine.Core;
using MinecraftPT.Game.Entities;
using MinecraftPT.Game.Physics;
using MinecraftPT.Game.World.Blocks.Services;
using MinecraftPT.Game.World.Environment;
using MinecraftPT.Game.World.Meshing;
using MinecraftPT.Graphics.Vulkan;
using MinecraftPT.Logging;
using MinecraftPT.Platform.Glfw;
using MinecraftPT.Streamline;

try
{
    Console.Write("");
}
catch (IOException)
{
    Console.SetOut(TextWriter.Null);
}

try
{
    Console.Error.Write("");
}
catch (IOException)
{
    Console.SetError(TextWriter.Null);
}

int exitCode = AppLauncher.Run(args);

// Environment.Exit гарантирует завершение процесса даже при живых нативных потоках (Streamline/драйвер)
Environment.Exit(exitCode);

public static class AppLauncher
{
    [Conditional("DEBUG")]
    private static void CheckDebug(ref bool isDebug) => isDebug = true;

    public static int Run(string[] args)
    {
        bool isDebug = false;
        CheckDebug(ref isDebug);
        Thread.CurrentThread.Name ??= "Main";

        // Настройки читаются до логгера: уровни логирования задаются в них же
        string settingsPath = GetSettingsPath(args);
        var settingsWarnings = new List<string>();
        var settings = SettingsLoader.Load(settingsPath, settingsWarnings);

        LogLevel fileLevel = settings.Logging.FileLevel ?? (isDebug ? LogLevel.Debug : LogLevel.Information);
        LogLevel consoleLevel = settings.Logging.ConsoleLevel ?? (isDebug ? LogLevel.Debug : LogLevel.Warning);

        // Провайдер освобождается после фабрики: последние записи успевают дописаться в файл
        using var fileProvider = new JsonFileLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.TimestampFormat = "HH:mm:ss.fff ";
            });
            builder.AddFilter<ConsoleLoggerProvider>(null, consoleLevel);
            builder.AddProvider(fileProvider);
            builder.AddFilter<JsonFileLoggerProvider>(null, fileLevel);
        });

        var appLogger = loggerFactory.CreateLogger(nameof(AppLauncher));
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            appLogger.LogCritical(e.ExceptionObject as Exception, "Unhandled exception on thread {Thread}", Thread.CurrentThread.Name ?? "unnamed");
            fileProvider.Flush(TimeSpan.FromSeconds(2));
        };

        // Нативный колбэк Streamline статический, поэтому логгер ему выдаётся до инициализации
        StreamlineAPI.Logger = loggerFactory.CreateLogger("MinecraftPT.Streamline");
        StreamlineAPI.EarlyInitStreamline();

        appLogger.LogInformation("Logging to {LogFile}", fileProvider.FilePath);
        appLogger.LogInformation("Settings loaded from {SettingsFile}", Path.GetFullPath(settingsPath));
        foreach (var warning in settingsWarnings)
            appLogger.LogWarning("Settings: {Warning}", warning);

        return Launch(settings, loggerFactory, appLogger);
    }

    // --settings <путь> — альтернативный файл настроек (например, для бенчмарка)
    private static string GetSettingsPath(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--settings")
                return Path.GetFullPath(args[i + 1]);
        }
        return Path.Combine(AppContext.BaseDirectory, SettingsLoader.DefaultFileName);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Launch(EngineSettings settings, ILoggerFactory loggerFactory, ILogger appLogger)
    {
        GlfwWindow? window = null;
        VulkanRenderPipeline? renderPipeline = null;
        World? world = null;
        ChunkRenderSystem? chunkRenderSystem = null;
        int exitCode = 0;

        try
        {
            // Режим бенчмарка: скрытое окно, детерминированная траектория, автоматический выход
            var bench = settings.Benchmark;
            window = bench.Enabled
                ? new GlfwWindow("MinecraftPT Engine (bench)", bench.Width, bench.Height, visible: false)
                : new GlfwWindow("MinecraftPT Engine", settings.Window.Width, settings.Window.Height, fullscreen: settings.Window.Fullscreen);
            var inputManager = new GlfwInputManager(window);

            var pipelineWindow = window;
            renderPipeline = StreamlineAPI.RunSilenced(() => new VulkanRenderPipeline(pipelineWindow, settings, loggerFactory));

            var blockService = new BlockService();
            var resourceService = new ResourceService(blockService);
            var worldStorage = new WorldStorage(settings.World.Name, settings.World.RenderDistance, loggerFactory);
            var worldGenerator = new TerrainWorldGenerator();
            world = new World(worldStorage, worldGenerator, settings.World.RenderDistance);

            var playerInputSystem = new PlayerInputSystem(inputManager, renderPipeline);
            var physicsSystem = new PhysicsSystem(world);
            var playerInteractionSystem = new PlayerInteractionSystem(inputManager, world, loggerFactory.CreateLogger<PlayerInteractionSystem>());

            var engineLogger = loggerFactory.CreateLogger<EngineApp>();
            var engineApp = new EngineApp(window, inputManager, renderPipeline, engineLogger);
            engineApp.CameraRef.SamplesPerPixel = (uint)settings.Render.SamplesPerPixel;

            var cameraSystem = new CameraSystem(engineApp, window, world, resourceService, settings.Render, inputManager, settings.Atmosphere, freezeTimeOfDay: bench.Enabled);
            chunkRenderSystem = new ChunkRenderSystem(engineApp, renderPipeline, world, resourceService, blockService, settings.World,
                loggerFactory.CreateLogger<ChunkRenderSystem>());

            unsafe
            {
                renderPipeline.Initialize([
                    new(0, VertexFormat.Half4, 0)     // Position (Half3) + PackedData (ushort) = 8 байт
                ], (uint)sizeof(ChunkVertex));        // Итоговый размер: 8 байт
            }

            engineApp.AddSystem(playerInputSystem);
            engineApp.AddSystem(physicsSystem);
            engineApp.AddSystem(playerInteractionSystem);
            if (bench.Enabled)
                engineApp.AddSystem(new BenchmarkSystem(window, BenchmarkOptions.FromSettings(bench)));
            engineApp.AddSystem(cameraSystem);
            engineApp.AddSystem(chunkRenderSystem);

            engineApp.Registry.Create()
                .With(new TransformComponent { ChunkPosition = new(0, 0, 12), LocalPosition = new(8, 8, 8) })
                .With(new VelocityComponent())
                .With(new PlayerControlledComponent());

            engineApp.Run();
        }
        catch (Exception ex)
        {
            appLogger.LogCritical(ex, "Unhandled exception, shutting down");
            exitCode = 1;
        }
        finally
        {
            // Порядок важен: сначала останавливаются фоновые потоки (они пишут в мир и создают GPU-меши),
            // затем сохраняется мир, и только потом освобождаются GPU-ресурсы и пайплайн.
            bool workersStopped = true;
            if (chunkRenderSystem != null)
                workersStopped = TryShutdownStep(appLogger, "stop chunk workers", () => chunkRenderSystem.StopWorkers(TimeSpan.FromSeconds(30)));

            if (world != null && !TryShutdownStep(appLogger, "save world", () => { world.DisposeAsync().AsTask().GetAwaiter().GetResult(); return true; }))
                exitCode = 1;

            if (workersStopped)
            {
                if (chunkRenderSystem != null) TryShutdownStep(appLogger, "dispose chunk render system", () => { chunkRenderSystem.Dispose(); return true; });
                if (renderPipeline != null) TryShutdownStep(appLogger, "dispose render pipeline", () => { renderPipeline.Dispose(); return true; });
            }
            else
            {
                appLogger.LogError("Chunk workers are still running, skipping GPU resource disposal");
                exitCode = 1;
            }

            if (window != null) TryShutdownStep(appLogger, "dispose window", () => { window.Dispose(); return true; });
        }

        return exitCode;
    }

    private static bool TryShutdownStep(ILogger logger, string name, Func<bool> step)
    {
        try
        {
            return step();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Shutdown step '{Step}' failed", name);
            return false;
        }
    }
}
