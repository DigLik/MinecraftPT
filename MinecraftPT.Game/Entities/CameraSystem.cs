using System.Numerics;

using MinecraftPT.Engine.Abstractions;
using MinecraftPT.Engine.Configuration;
using MinecraftPT.Engine.Core;
using MinecraftPT.Engine.ECS;
using MinecraftPT.Engine.Input;

using MinecraftPT.Game.World.Blocks;
using MinecraftPT.Game.World.Blocks.Services;
using MinecraftPT.Game.World.Environment;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.Entities;

public class CameraSystem(
    EngineApp engine,
    IWindow window,
    MinecraftPT.Game.World.Environment.World? world = null,
    IResourceService? resourceService = null,
    RenderSettings? renderSettings = null,
    IInputManager? inputManager = null,
    AtmosphereSettings? atmosphereSettings = null,
    bool freezeTimeOfDay = false) : ISystem
{
    private const float MaxScrubSpeed = 0.35f;
    private const float ScrubAccelRate = 2.0f;

    private readonly RenderSettings _render = renderSettings ?? new RenderSettings();
    private readonly AtmosphereSettings _atmosphere = atmosphereSettings ?? new AtmosphereSettings();
    private float _timeOfDay = Wrap01((atmosphereSettings ?? new AtmosphereSettings()).InitialTimeOfDay);
    private float _scrubSpeed;
    private int _scrubDirection;

    public void Update(Registry registry, in Time time)
    {
        UpdateTimeOfDay(MathF.Max(0.0f, (float)time.DeltaTime));

        foreach (var item in registry.GetView<TransformComponent, PlayerControlledComponent>())
        {
            ref var transform = ref item.Comp1;

            float pitch = transform.Rotation.X;
            float yaw = transform.Rotation.Y;

            float cx = MathF.Sin(yaw) * MathF.Cos(pitch);
            float cy = MathF.Cos(yaw) * MathF.Cos(pitch);
            float cz = MathF.Sin(pitch);

            var forward = new Vector3(cx, cy, cz);
            var up = new Vector3(0, 0, 1);
            var right = Vector3.Normalize(Vector3.Cross(forward, up));
            var orthoUp = Vector3.Cross(right, forward);

            var chunkPos = transform.ChunkPosition;
            var localPos = transform.LocalPosition;
            localPos.Z += PlayerEyeHeight;

            var view = Matrix4x4.CreateLookAt(
                localPos, localPos + forward, up
            );

            float aspect = window.FramebufferSize.X / (float)Math.Max(1, window.FramebufferSize.Y);
            var proj = Matrix4x4.CreatePerspectiveFieldOfView(_render.FieldOfViewRadians, aspect, _render.NearPlane, _render.FarPlane);
            proj.M33 = -proj.M33 - 1.0f;
            proj.M43 = -proj.M43;

            proj.M22 *= -1;

            if (engine.RenderPipeline.GetPredictedCamera(out var predView, out var predProj))
            {
                view = predView;
                proj = predProj;
            }

            var viewProj = view * proj;

            Matrix4x4.Invert(viewProj, out var invViewProj);

            var sunDir = ComputeSunDirection();

            ref var cam = ref engine.CameraRef;

            if (cam.ViewProjection != default)
            {
                if (chunkPos != cam.ChunkPosition)
                {
                    var deltaChunk = chunkPos - cam.ChunkPosition;
                    var offset = new Vector3(deltaChunk.X * 16.0f, deltaChunk.Y * 16.0f, deltaChunk.Z * 16.0f);
                    cam.PrevViewProjection = Matrix4x4.CreateTranslation(offset) * cam.ViewProjection;
                }
                else
                {
                    cam.PrevViewProjection = cam.ViewProjection;
                }
            }
            else
            {
                cam.PrevViewProjection = viewProj;
            }

            cam.ViewProjection = viewProj;
            cam.InverseViewProjection = invViewProj;
            cam.ChunkPosition = chunkPos;
            cam.LocalPosition = localPos;
            cam.SunDirection = new Vector4(sunDir.X, sunDir.Y, sunDir.Z, 0.0f);
            cam.CameraUp = orthoUp;
            cam.CameraRight = right;
            cam.CameraFwd = forward;
            cam.Time = (float)time.TotalTime;

            // Определение оптической среды камеры (Medium Tracking)
            int blockX = (int)MathF.Floor(chunkPos.X * 16.0f + localPos.X);
            int blockY = (int)MathF.Floor(chunkPos.Y * 16.0f + localPos.Y);
            int blockZ = (int)MathF.Floor(chunkPos.Z * 16.0f + localPos.Z);
            BlockId headBlock = world?.GetBlock(new Vector3Int(blockX, blockY, blockZ)) ?? BlockId.Air;

            int waterMatIdx = resourceService?.GetSpecialMaterialIndex(SpecialMaterialId.Water) ?? 9;
            if (headBlock == BlockId.Water)
            {
                cam.CameraMediumId = (uint)waterMatIdx; // Water
                cam.CameraMediumIor = 1.333f;
            }
            else
            {
                cam.CameraMediumId = 0; // Air
                cam.CameraMediumIor = 1.0f;
            }

            break;
        }
    }

    private void UpdateTimeOfDay(float dt)
    {
        if (freezeTimeOfDay)
            return;

        if (_atmosphere.DayCycleEnabled && !_atmosphere.Paused && _atmosphere.DayLengthSeconds > 0.0f)
            _timeOfDay = Wrap01(_timeOfDay + dt / _atmosphere.DayLengthSeconds);

        if (inputManager == null)
            return;

        bool left = inputManager.IsKey(Key.BracketLeft);
        bool right = inputManager.IsKey(Key.BracketRight);
        int dir = (right ? 1 : 0) - (left ? 1 : 0);
        if (dir != 0)
        {
            if (dir != _scrubDirection)
            {
                _scrubDirection = dir;
                _scrubSpeed = 0.0f;
            }

            _scrubSpeed += (MaxScrubSpeed - _scrubSpeed) * (1.0f - MathF.Exp(-ScrubAccelRate * dt));
            _timeOfDay = Wrap01(_timeOfDay + dir * _scrubSpeed * dt);
        }
        else
        {
            _scrubDirection = 0;
            _scrubSpeed = 0.0f;
        }
    }

    private Vector3 ComputeSunDirection()
    {
        float az = _atmosphere.SunAzimuthDegrees * (MathF.PI / 180.0f);
        float elMax = _atmosphere.SunMaxElevationDegrees * (MathF.PI / 180.0f);
        var horiz = new Vector3(MathF.Cos(az), MathF.Sin(az), 0.0f);
        var right = new Vector3(-MathF.Sin(az), MathF.Cos(az), 0.0f);
        var tiltAxis = MathF.Sin(elMax) * Vector3.UnitZ + MathF.Cos(elMax) * right;
        float theta = _timeOfDay * MathF.Tau;
        return Vector3.Normalize(MathF.Cos(theta) * horiz + MathF.Sin(theta) * tiltAxis);
    }

    private static float Wrap01(float value)
    {
        float wrapped = value % 1.0f;
        if (wrapped < 0.0f) wrapped += 1.0f;
        return wrapped >= 1.0f ? 0.0f : wrapped;
    }
}