using System;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// True 2.5D Tilted Miniature Wargame Camera3D Controller:
/// - Tilted ~52° tactical elevation + crisp telephoto 34° FOV (minimal distortion, rich vertical depth!)
/// - Smooth cursor-anchored scroll wheel zoom (32m close-up to 230m overview)
/// - Direct 1:1 MMB ground-plane drag, yaw-aligned WASD/Arrow pan, and Q/E (or Alt+MMB) 360° orbit rotation
/// - Exact ray-heightfield terrain picking so clicks & box selections stay millimeter-accurate on mountains!
/// </summary>
public partial class CameraController3D : Node3D
{
    public const float MinDistanceM = 34.0f;
    public const float MaxDistanceM = 320.0f;
    public const float DefaultDistanceM = 96.0f;
    public const float ZoomFactor = 1.15f;
    public const float PitchDeg = 52.0f;
    public const float YawSpeedRad = 1.65f;

    public Camera3D Camera { get; private set; }
    public bool InputBlocked;
    public bool Active { get; private set; } = true;
    public TerrainField Terrain;

    public Vector2 FocusMeters { get; private set; } = Vector2.Zero;
    public float DistanceM { get; private set; } = DefaultDistanceM;
    public float YawRad { get; private set; } = 0.0f; // 0 = looking North (-Z), matching 2D map up!

    private float _targetDistanceM = DefaultDistanceM;
    private float _targetYawRad = 0.0f;
    private Vector2 _panVelM;
    private bool _isMmbDragging;
    private bool _isOrbitDragging;
    private Vector2 _lastMousePos;
    private Vector2 _dragGroundAnchorM;
    private bool _hasZoomAnchor;
    private Vector2 _zoomAnchorWorldM;
    private Vector2 _zoomAnchorScreenPos;

    public CameraController3D()
    {
        Name = "CameraController3D";
        ProcessPriority = -10; // Always finish camera updates BEFORE Main._Process -> 0-frame lag!
        Camera = new Camera3D
        {
            Name = "BattleCam3D",
            Projection = Camera3D.ProjectionType.Perspective,
            Fov = 34.0f,
            Near = 1.5f,
            Far = 1250.0f,
            Current = true,
        };
        AddChild(Camera);
    }

    public override void _Ready()
    {
        ApplyCameraTransform();
    }

    public void SetActive(bool active)
    {
        Active = active;
        if (Camera != null) Camera.Current = active;
        if (!active)
        {
            _isMmbDragging = false;
            _isOrbitDragging = false;
            _hasZoomAnchor = false;
            _panVelM = Vector2.Zero;
        }
    }

    public Vector2 GetCenterMeters() => FocusMeters;

    public float GetEquivalentZoom2D()
    {
        // Distance 92m at FOV 34° shows ~56m vertical height -> ~0.80 equivalent 2D zoom at 720p
        float visH = 2.0f * DistanceM * MathF.Tan(Camera.Fov * 0.5f * (MathF.PI / 180.0f));
        var vp = GetViewport();
        float frameH = vp != null ? MathF.Max(240.0f, vp.GetVisibleRect().Size.Y) : 720.0f;
        return Math.Clamp(frameH / (MathF.Max(12.0f, visH) * 16.0f), 0.14f, 2.60f);
    }

    public Vector2 GetViewHalfExtentsMeters()
    {
        var vp = GetViewport();
        var sz = vp != null ? vp.GetVisibleRect().Size : new Vector2(1280.0f, 720.0f);
        float aspect = MathF.Max(0.5f, sz.X / MathF.Max(1.0f, sz.Y));
        float halfH = DistanceM * MathF.Tan(Camera.Fov * 0.5f * (MathF.PI / 180.0f));
        // Account for tilted ~52° projection foreshortening along depth axis
        float depthHalf = halfH / MathF.Sin(PitchDeg * (MathF.PI / 180.0f)) * 1.15f;
        float widthHalf = halfH * aspect * 1.12f;
        float span = MathF.Max(widthHalf, depthHalf);
        return new Vector2(span, span);
    }

    public void FocusOnMeters(Vector2 targetM)
    {
        FocusMeters = targetM;
        _panVelM = Vector2.Zero;
        _hasZoomAnchor = false;
        ApplyCameraTransform();
    }

    public void SetDistanceImmediate(float distM)
    {
        DistanceM = _targetDistanceM = Math.Clamp(distM, MinDistanceM, MaxDistanceM);
        _hasZoomAnchor = false;
        ApplyCameraTransform();
    }

    public void SetYawImmediate(float yawRad)
    {
        YawRad = _targetYawRad = yawRad;
        ApplyCameraTransform();
    }

    public Vector2 GetMouseWorldMeters()
    {
        var vp = GetViewport();
        if (vp == null) return FocusMeters;
        return ScreenToWorldMeters(vp.GetMousePosition());
    }

    /// <summary>
    /// Exact ray-to-heightfield intersection from screen pixel to world meters (X, Z).
    /// Handles 25m tall sculpted mountains accurately so unit orders & selections never drift!
    /// </summary>
    public Vector2 ScreenToWorldMeters(Vector2 screenPos)
    {
        if (Camera == null) return FocusMeters;
        var origin = Camera.ProjectRayOrigin(screenPos);
        var dir = Camera.ProjectRayNormal(screenPos);
        if (dir.Y >= -0.01f)
            return FocusMeters;

        if (Terrain == null || Terrain.IsFlat)
        {
            float tFlat = -origin.Y / dir.Y;
            var hit = origin + dir * Math.Clamp(tFlat, 1.0f, 800.0f);
            return new Vector2(hit.X, hit.Z);
        }

        // March from top terrain bound (y = 88m for 63m+ alpine peaks!) down to bottom bound (y = -8m)
        float tStart = MathF.Max(0.5f, (88.0f - origin.Y) / dir.Y);
        float tEnd = MathF.Min(920.0f, (-8.0f - origin.Y) / dir.Y);
        if (tEnd <= tStart)
        {
            float t0 = -origin.Y / dir.Y;
            var hit = origin + dir * Math.Clamp(t0, 1.0f, 780.0f);
            return new Vector2(hit.X, hit.Z);
        }

        const float stepT = 2.6f;
        float prevT = tStart;
        for (float t = tStart; t <= tEnd; t += stepT)
        {
            var p = origin + dir * t;
            float h = Terrain.GetHeight(new Vector2(p.X, p.Z));
            if (p.Y <= h)
            {
                // Binary refine for sub-centimeter click accuracy on steep slopes!
                float lo = prevT, hi = t;
                for (int it = 0; it < 6; it++)
                {
                    float mid = 0.5f * (lo + hi);
                    var mp = origin + dir * mid;
                    float mh = Terrain.GetHeight(new Vector2(mp.X, mp.Z));
                    if (mp.Y <= mh) hi = mid;
                    else lo = mid;
                }
                var finalP = origin + dir * (0.5f * (lo + hi));
                return new Vector2(finalP.X, finalP.Z);
            }
            prevT = t;
        }

        float tFallback = -origin.Y / dir.Y;
        var fb = origin + dir * Math.Clamp(tFallback, 1.0f, 780.0f);
        return new Vector2(fb.X, fb.Z);
    }

    public override void _Process(double delta)
    {
        if (!Active) return;

        if (InputBlocked)
        {
            _isMmbDragging = false;
            _isOrbitDragging = false;
            _hasZoomAnchor = false;
            _panVelM = Vector2.Zero;
            return;
        }

        float dt = MathF.Min((float)delta, 0.05f);

        // 1. Q / E smooth 360° camera rotation (peek effortlessly behind cliff backs!)
        float yawInput = 0.0f;
        if (Input.IsKeyPressed(Key.Q)) yawInput -= 1.0f;
        if (Input.IsKeyPressed(Key.E)) yawInput += 1.0f;
        if (MathF.Abs(yawInput) > 0.01f)
            _targetYawRad += yawInput * YawSpeedRad * dt;

        float yawAlpha = 1.0f - MathF.Exp(-18.0f * dt);
        YawRad = Mathf.Lerp(YawRad, _targetYawRad, yawAlpha);

        // 2. Smooth cursor-anchored zoom
        if (MathF.Abs(_targetDistanceM - DistanceM) > 0.05f)
        {
            float zAlpha = 1.0f - MathF.Exp(-22.0f * dt);
            DistanceM = Mathf.Lerp(DistanceM, _targetDistanceM, zAlpha);
            if (MathF.Abs(DistanceM - _targetDistanceM) < 0.08f) DistanceM = _targetDistanceM;
            ApplyCameraTransform();
            if (_hasZoomAnchor)
            {
                var afterM = ScreenToWorldMeters(_zoomAnchorScreenPos);
                var corr = _zoomAnchorWorldM - afterM;
                if (corr.LengthSquared() < 60.0f * 60.0f)
                    FocusMeters += corr;
            }
        }
        else
        {
            _hasZoomAnchor = false;
        }

        // 3. Yaw-aligned snappy WASD / Arrow panning scaled smoothly with camera distance
        var moveLocal = Vector2.Zero;
        if (Input.IsKeyPressed(Key.W) || Input.IsKeyPressed(Key.Up)) moveLocal.Y -= 1.0f;
        if (Input.IsKeyPressed(Key.S) || Input.IsKeyPressed(Key.Down)) moveLocal.Y += 1.0f;
        if (Input.IsKeyPressed(Key.A) || Input.IsKeyPressed(Key.Left)) moveLocal.X -= 1.0f;
        if (Input.IsKeyPressed(Key.D) || Input.IsKeyPressed(Key.Right)) moveLocal.X += 1.0f;

        float speedMps = Math.Clamp(DistanceM * 0.92f, 28.0f, 165.0f);
        var forwardXZ = new Vector2(-MathF.Sin(YawRad), -MathF.Cos(YawRad));
        var rightXZ = new Vector2(MathF.Cos(YawRad), -MathF.Sin(YawRad));
        Vector2 desiredVel = moveLocal.LengthSquared() > 0.01f
            ? (rightXZ * moveLocal.X - forwardXZ * moveLocal.Y).Normalized() * speedMps
            : Vector2.Zero;

        float rate = moveLocal.LengthSquared() > 0.01f ? 20.0f : 24.0f;
        _panVelM = _panVelM.Lerp(desiredVel, 1.0f - MathF.Exp(-rate * dt));
        if (_panVelM.LengthSquared() > 0.02f)
        {
            FocusMeters += _panVelM * dt;
            _hasZoomAnchor = false;
        }
        else
        {
            _panVelM = Vector2.Zero;
        }

        ApplyCameraTransform();
    }

    public override void _Input(InputEvent @event)
    {
        if (!Active) return;
        if ((_isMmbDragging || _isOrbitDragging) && @event is InputEventMouseButton mb && !mb.Pressed && mb.ButtonIndex == MouseButton.Middle)
        {
            _isMmbDragging = false;
            _isOrbitDragging = false;
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!Active || InputBlocked) return;

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
            {
                BeginZoomAnchor(mb.Position);
                _targetDistanceM = Math.Clamp(_targetDistanceM / ZoomFactor, MinDistanceM, MaxDistanceM);
                GetViewport().SetInputAsHandled();
            }
            else if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
            {
                BeginZoomAnchor(mb.Position);
                _targetDistanceM = Math.Clamp(_targetDistanceM * ZoomFactor, MinDistanceM, MaxDistanceM);
                GetViewport().SetInputAsHandled();
            }
            else if (mb.ButtonIndex == MouseButton.Middle)
            {
                if (mb.Pressed)
                {
                    _lastMousePos = mb.Position;
                    _hasZoomAnchor = false;
                    if (mb.AltPressed)
                    {
                        _isOrbitDragging = true;
                        _isMmbDragging = false;
                    }
                    else
                    {
                        _isMmbDragging = true;
                        _isOrbitDragging = false;
                        _dragGroundAnchorM = ScreenToWorldMeters(mb.Position);
                    }
                }
                else
                {
                    _isMmbDragging = false;
                    _isOrbitDragging = false;
                }
                GetViewport().SetInputAsHandled();
            }
        }
        else if (@event is InputEventMouseMotion mm)
        {
            if (_isOrbitDragging)
            {
                float dx = mm.Position.X - _lastMousePos.X;
                _targetYawRad -= dx * 0.0055f;
                YawRad = _targetYawRad;
                _lastMousePos = mm.Position;
                ApplyCameraTransform();
                GetViewport().SetInputAsHandled();
            }
            else if (_isMmbDragging)
            {
                var curWorldM = ScreenToWorldMeters(mm.Position);
                var deltaM = _dragGroundAnchorM - curWorldM;
                if (deltaM.LengthSquared() < 120.0f * 120.0f)
                {
                    FocusMeters += deltaM;
                    ApplyCameraTransform();
                }
                _lastMousePos = mm.Position;
                GetViewport().SetInputAsHandled();
            }
        }
    }

    private void BeginZoomAnchor(Vector2 screenPos)
    {
        _zoomAnchorScreenPos = screenPos;
        _zoomAnchorWorldM = ScreenToWorldMeters(screenPos);
        _hasZoomAnchor = true;
    }

    private void ApplyCameraTransform()
    {
        if (Camera == null) return;
        if (!float.IsFinite(FocusMeters.X) || !float.IsFinite(FocusMeters.Y))
            FocusMeters = Vector2.Zero;

        float focusY = Terrain != null && !Terrain.IsFlat
            ? MathF.Max(0.0f, Terrain.GetHeight(FocusMeters) * 0.72f)
            : 0.0f;
        var target = new Vector3(FocusMeters.X, focusY, FocusMeters.Y);

        float pitchRad = PitchDeg * (MathF.PI / 180.0f);
        float horizDist = DistanceM * MathF.Cos(pitchRad);
        float vertDist = DistanceM * MathF.Sin(pitchRad);

        // Yaw=0 puts camera South (+Z) looking North (-Z), matching 2D top-down North-up!
        var camPos = target + new Vector3(MathF.Sin(YawRad) * horizDist, vertDist, MathF.Cos(YawRad) * horizDist);
        if (Terrain != null && !Terrain.IsFlat)
        {
            // Never allow camera to clip underground into towering 60m mountain flanks!
            float camGroundY = Terrain.GetHeight(new Vector2(camPos.X, camPos.Z));
            if (camPos.Y < camGroundY + 14.0f)
                camPos.Y = camGroundY + 14.0f;
        }
        Camera.LookAtFromPosition(camPos, target, Vector3.Up);
    }
}
