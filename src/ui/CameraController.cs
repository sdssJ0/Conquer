using System;
using Conquerer.Render;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Responsive top-down tactical camera controller:
/// - Smooth cursor-anchored scroll wheel zoom (zooms toward/away from mouse pointer)
/// - Uncapped 1:1 MMB drag (never feels sluggish or mud-locked)
/// - Crisp damped WASD/Arrow panning scaled gracefully to zoom level
/// </summary>
public partial class CameraController : Camera2D
{
    public const float PanSpeedPx = 780.0f;
    public const float MinZoom = 0.14f;
    public const float MaxZoom = 2.60f;
    public const float ZoomStep = 1.15f;

    [Export(PropertyHint.Range, "20.0,220.0,1.0")] public float MaxPanMps { get; set; } = 135.0f;

    public bool InputBlocked;
    public bool CommanderLockEnabled;
    private Vector2 _dragPx;
    private Vector2 _panVelPx;
    private bool _isMmbDragging;
    private Vector2 _lastMousePos;

    private float _targetZoom = 0.78f;
    private bool _hasZoomAnchor;
    private Vector2 _zoomAnchorWorldPx;
    private Vector2 _zoomAnchorScreenOffPx;

    public void FocusOnMeters(Vector2 targetM)
    {
        _dragPx = Vector2.Zero;
        _panVelPx = Vector2.Zero;
        _hasZoomAnchor = false;
        Position = targetM * RenderConstants.PixelsPerMeter;
    }

    public void TrackCommanderMeters(Vector2 targetM, float dt)
    {
        _dragPx = Vector2.Zero;
        _panVelPx = Vector2.Zero;
        _hasZoomAnchor = false;
        var targetPx = targetM * RenderConstants.PixelsPerMeter;
        if (Position.DistanceSquaredTo(targetPx) > 900.0f * 900.0f || dt <= 0.0f)
        {
            Position = targetPx;
            return;
        }
        float alpha = 1.0f - MathF.Exp(-22.0f * MathF.Min(dt, 0.05f));
        Position = Position.Lerp(targetPx, alpha);
    }

    public void SetZoomImmediate(float zoomVal)
    {
        float z = Math.Clamp(zoomVal, MinZoom, MaxZoom);
        _targetZoom = z;
        _hasZoomAnchor = false;
        Zoom = new Vector2(z, z);
    }

    public Vector2 GetCenterMeters() => Position / RenderConstants.PixelsPerMeter;

    public Vector2 GetViewHalfExtentsMeters()
    {
        var vp = GetViewport();
        var vpSize = vp != null ? vp.GetVisibleRect().Size : new Vector2(1280.0f, 720.0f);
        float z = MathF.Max(Zoom.X, 0.1f);
        return (vpSize * 0.5f) / (z * RenderConstants.PixelsPerMeter);
    }

    public override void _Ready()
    {
        Enabled = true;
        Position = Vector2.Zero;
        _targetZoom = 0.78f;
        Zoom = new Vector2(_targetZoom, _targetZoom);
    }

    public override void _Process(double delta)
    {
        // Keep external assignments to Zoom (e.g. map reset) synchronized with _targetZoom
        if (!_hasZoomAnchor && MathF.Abs(Zoom.X - _targetZoom) > 0.002f)
            _targetZoom = Math.Clamp(Zoom.X, MinZoom, MaxZoom);

        if (InputBlocked)
        {
            _dragPx = Vector2.Zero;
            _panVelPx = Vector2.Zero;
            _isMmbDragging = false;
            _hasZoomAnchor = false;
            return;
        }

        float dt = MathF.Min((float)delta, 0.05f);

        // 1. Smooth cursor-anchored zoom interpolation
        if (MathF.Abs(_targetZoom - Zoom.X) > 0.0008f)
        {
            float alpha = 1.0f - MathF.Exp(-24.0f * dt);
            float newZ = Mathf.Lerp(Zoom.X, _targetZoom, alpha);
            if (MathF.Abs(newZ - _targetZoom) < 0.001f) newZ = _targetZoom;
            Zoom = new Vector2(newZ, newZ);
            if (_hasZoomAnchor && !CommanderLockEnabled)
                Position = _zoomAnchorWorldPx - _zoomAnchorScreenOffPx / MathF.Max(newZ, 0.1f);
        }
        else
        {
            _hasZoomAnchor = false;
        }

        // In Commander-Lock mode, camera can ONLY move by riding the Player Avatar via WASD!
        if (CommanderLockEnabled)
        {
            _dragPx = Vector2.Zero;
            _panVelPx = Vector2.Zero;
            _isMmbDragging = false;
            return;
        }

        // 2. Direct 1:1 MMB drag (zero artificial speed cap -> instant tactile follow)
        float invZoom = 1.0f / MathF.Max(Zoom.X, 0.1f);
        if (_dragPx.LengthSquared() > 0.0001f)
        {
            Position += _dragPx * invZoom;
            _dragPx = Vector2.Zero;
            _hasZoomAnchor = false;
        }

        // 3. Snappy WASD / Arrow pan with tight exponential acceleration & deceleration
        var moveDir = Vector2.Zero;
        if (Input.IsKeyPressed(Key.W) || Input.IsKeyPressed(Key.Up)) moveDir.Y -= 1.0f;
        if (Input.IsKeyPressed(Key.S) || Input.IsKeyPressed(Key.Down)) moveDir.Y += 1.0f;
        if (Input.IsKeyPressed(Key.A) || Input.IsKeyPressed(Key.Left)) moveDir.X -= 1.0f;
        if (Input.IsKeyPressed(Key.D) || Input.IsKeyPressed(Key.Right)) moveDir.X += 1.0f;

        Vector2 desiredVel = moveDir.LengthSquared() > 0.01f ? moveDir.Normalized() * PanSpeedPx : Vector2.Zero;
        float rate = moveDir.LengthSquared() > 0.01f ? 22.0f : 26.0f;
        _panVelPx = _panVelPx.Lerp(desiredVel, 1.0f - MathF.Exp(-rate * dt));
        if (_panVelPx.LengthSquared() > 0.25f)
        {
            var step = (_panVelPx * dt * invZoom).LimitLength(MaxPanMps * RenderConstants.PixelsPerMeter * dt);
            Position += step;
            _hasZoomAnchor = false;
        }
        else
        {
            _panVelPx = Vector2.Zero;
        }
    }

    public override void _Input(InputEvent @event)
    {
        // Always catch MMB release even if cursor slid over a HUD control!
        if (_isMmbDragging && @event is InputEventMouseButton mb && !mb.Pressed && mb.ButtonIndex == MouseButton.Middle)
            _isMmbDragging = false;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (InputBlocked) return;
        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Middle)
            {
                if (CommanderLockEnabled) return;
                _isMmbDragging = mb.Pressed;
                _lastMousePos = mb.Position;
                if (mb.Pressed) _hasZoomAnchor = false;
                GetViewport().SetInputAsHandled();
            }
            else if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelUp)
            {
                ApplyCursorZoom(ZoomStep, mb.Position);
                GetViewport().SetInputAsHandled();
            }
            else if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelDown)
            {
                ApplyCursorZoom(1.0f / ZoomStep, mb.Position);
                GetViewport().SetInputAsHandled();
            }
        }
        else if (@event is InputEventMouseMotion mm && _isMmbDragging && !CommanderLockEnabled)
        {
            var deltaScreen = mm.Position - _lastMousePos;
            _lastMousePos = mm.Position;
            _dragPx -= deltaScreen;
            GetViewport().SetInputAsHandled();
        }
    }

    private void ApplyCursorZoom(float factor, Vector2 screenPos)
    {
        var vp = GetViewport();
        var vpSize = vp != null ? vp.GetVisibleRect().Size : new Vector2(1280.0f, 720.0f);
        var screenOff = screenPos - vpSize * 0.5f;
        float curZ = MathF.Max(Zoom.X, 0.1f);
        _zoomAnchorScreenOffPx = screenOff;
        _zoomAnchorWorldPx = Position + screenOff / curZ;
        _targetZoom = Math.Clamp(_targetZoom * factor, MinZoom, MaxZoom);
        _hasZoomAnchor = true;
    }
}
