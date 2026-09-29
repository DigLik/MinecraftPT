using System.Numerics;

using MinecraftPT.Engine.Abstractions;
using MinecraftPT.Engine.Core;
using MinecraftPT.Engine.ECS;
using MinecraftPT.Engine.Input;

namespace MinecraftPT.Game.Entities;

#pragma warning disable CS9113
public class PlayerInputSystem(IInputManager inputManager, IRenderPipeline? renderPipeline = null) : ISystem
#pragma warning restore CS9113
{
    private const float WalkSpeed = 10.0f;
    private const float SpeedMultiplier = 2.5f;
    private const float SpectatorSpeed = 150.0f;
    private const float JumpForce = 9.0f;
    private const float MouseSensitivity = 0.002f;

    private Vector2 _lastMousePos;

    public void Update(Registry registry, in Time time)
    {
        if (inputManager.IsKeyDown(Key.Tab))
            inputManager.ToggleMouseCapture();

        if (inputManager.IsKeyDown(Key.Escape))
            inputManager.CloseWindow();

        foreach (var item in registry.GetView<VelocityComponent, TransformComponent, PlayerControlledComponent>())
        {
            ref var velocity = ref item.Comp1;
            ref var transform = ref item.Comp2;
            ref var playerCtrl = ref item.Comp3;

            if (inputManager.IsKeyDown(Key.F1))
                playerCtrl.IsSpectatorMode = !playerCtrl.IsSpectatorMode;

            if (inputManager.IsMouseCaptured)
            {
                var mousePos = inputManager.MousePosition;
                if (_lastMousePos == default) _lastMousePos = mousePos;

                float deltaX = mousePos.X - _lastMousePos.X;
                float deltaY = mousePos.Y - _lastMousePos.Y;

                transform.Rotation.Y += deltaX * MouseSensitivity;
                transform.Rotation.X -= deltaY * MouseSensitivity;

                transform.Rotation.X = Math.Clamp(transform.Rotation.X, -MathF.PI / 2.0f + 0.01f, MathF.PI / 2.0f - 0.01f);

                _lastMousePos = mousePos;
            }
            else
            {
                _lastMousePos = default;
            }

            float yaw = transform.Rotation.Y;
            float pitch = transform.Rotation.X;

            Vector3 forward, right;

            if (playerCtrl.IsSpectatorMode)
            {
                forward = Vector3.Normalize(new(
                    MathF.Sin(yaw) * MathF.Cos(pitch),
                    MathF.Cos(yaw) * MathF.Cos(pitch),
                    MathF.Sin(pitch)
                ));
            }
            else
            {
                forward = Vector3.Normalize(new(MathF.Sin(yaw), MathF.Cos(yaw), 0));
            }

            right = Vector3.Normalize(new(MathF.Cos(yaw), -MathF.Sin(yaw), 0));

            Vector3 moveDir = Vector3.Zero;

            if (inputManager.IsKey(Key.W)) moveDir += forward;
            if (inputManager.IsKey(Key.S)) moveDir -= forward;
            if (inputManager.IsKey(Key.D)) moveDir += right;
            if (inputManager.IsKey(Key.A)) moveDir -= right;

            float currentSpeed = playerCtrl.IsSpectatorMode ? SpectatorSpeed : WalkSpeed;

            if (inputManager.IsKey(Key.ControlLeft))
                currentSpeed *= SpeedMultiplier;

            if (moveDir.LengthSquared() > 0)
            {
                moveDir = Vector3.Normalize(moveDir);
                velocity.Velocity.X = moveDir.X * currentSpeed;
                velocity.Velocity.Y = moveDir.Y * currentSpeed;

                if (playerCtrl.IsSpectatorMode)
                    velocity.Velocity.Z = moveDir.Z * currentSpeed;
            }
            else
            {
                velocity.Velocity.X = 0;
                velocity.Velocity.Y = 0;

                if (playerCtrl.IsSpectatorMode)
                    velocity.Velocity.Z = 0;
            }

            if (playerCtrl.IsSpectatorMode)
            {
                if (inputManager.IsKey(Key.Space)) velocity.Velocity.Z += currentSpeed;
                if (inputManager.IsKey(Key.ShiftLeft)) velocity.Velocity.Z -= currentSpeed;
            }
            else
            {
                if (velocity.IsOnGround && inputManager.IsKey(Key.Space))
                {
                    velocity.Velocity.Z = JumpForce;
                    velocity.IsOnGround = false;
                }
            }
        }
    }
}