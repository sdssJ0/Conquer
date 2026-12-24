using System;
using System.Collections.Generic;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Preview order entry emitted by CommandController during RMB drag.
/// </summary>
public sealed class PreviewOrderItem
{
    public Vector2 TargetPos;
    public float TargetFacing;
    public Vector2 GuideOrigin;
    public int GuideEnemyId = -1;
    public bool GuideSiege;
    public string Mode = "move";
    public bool PreviewValid = true;
    public Vector2[] WorldSlots;
    public Vector2[] LocalSlots;
    public Vector2 DragLineStart = Vector2.Inf;
    public Vector2 DragLineEnd = Vector2.Inf;
}

/// <summary>
/// Shared selection &amp; interaction state snapshot passed from CommandController to view layers.
/// </summary>
public sealed class InteractionState
{
    public IReadOnlyList<int> SelectedSquadIds = Array.Empty<int>();
    public IReadOnlyList<int> SelectedSoldierIds = Array.Empty<int>();
    public int SelectedFortressId = -1;
    public int HoveredSquadId = -1;
    public bool IsBoxSelecting;
    public bool IsSoldierBox;
    public Rect2 SelectionRectWorld;
    public bool IsRmbDragging;
    public bool IsPatrolTargeting;
    public Vector2 PatrolCursorWorld;
    public bool IsSplitBrushActive;
    public string SplitBrushLabel = string.Empty;
    public Vector2 SplitBrushCursorWorld;
    public bool IsCurvePaintActive;
    public bool CurveAwaitingFocus;
    public Vector2[] CurvePointsWorld = Array.Empty<Vector2>();
    public Vector2 CurveFocusWorld;
    public Vector2[] CurvePreviewSlots = Array.Empty<Vector2>();
    public IReadOnlyList<PreviewOrderItem> PreviewOrders = Array.Empty<PreviewOrderItem>();
}

/// <summary>
/// Layer 4 (z_index = 40): Active interaction preview overlay.
/// Renders left-click box selection rectangle and right-click drag move/detach
/// target point + facing arrow + formation slot preview dots.
/// Ported from src/render/interaction_overlay.gd.
/// </summary>
public partial class InteractionOverlay : Node2D
{
    public int RedrawCount { get; private set; }

    private bool _isBoxSelecting;
    private bool _isSoldierBox;
    private Rect2 _selectionRectWorld;
    private bool _isRmbDragging;
    private bool _isPatrolTargeting;
    private Vector2 _patrolCursorWorld;
    private bool _isSplitBrushActive;
    private string _splitBrushLabel = string.Empty;
    private Vector2 _splitBrushCursorWorld;
    private bool _isCurvePaintActive;
    private bool _curveAwaitingFocus;
    private Vector2[] _curvePointsWorld = Array.Empty<Vector2>();
    private Vector2 _curveFocusWorld;
    private Vector2[] _curvePreviewSlots = Array.Empty<Vector2>();
    private IReadOnlyList<int> _selectedSquadIds = Array.Empty<int>();
    private IReadOnlyList<PreviewOrderItem> _previewOrders = Array.Empty<PreviewOrderItem>();
    private BattleWorld _world;
    private Vector2 _cameraCenter;
    private float _zoom = 1.0f;
    private bool _wasActive;

    public InteractionOverlay()
    {
        Name = "InteractionOverlay";
        ZIndex = RenderConstants.ZInteractionOverlay;
    }

    public void Sync(InteractionState state = null, BattleWorld world = null, Vector2 cameraCenter = default, float zoom = 1.0f)
    {
        _world = world;
        _cameraCenter = cameraCenter;
        _zoom = MathF.Max(zoom, 0.01f);
        _isBoxSelecting = false;
        _isSoldierBox = false;
        _isRmbDragging = false;
        _isPatrolTargeting = false;
        _isSplitBrushActive = false;
        _splitBrushLabel = string.Empty;
        _isCurvePaintActive = false;
        _curveAwaitingFocus = false;
        _curvePointsWorld = Array.Empty<Vector2>();
        _curvePreviewSlots = Array.Empty<Vector2>();
        _selectedSquadIds = Array.Empty<int>();
        _previewOrders = Array.Empty<PreviewOrderItem>();

        if (state != null)
        {
            _isBoxSelecting = state.IsBoxSelecting;
            _isSoldierBox = state.IsSoldierBox;
            _selectionRectWorld = state.SelectionRectWorld;
            _isRmbDragging = state.IsRmbDragging;
            _isPatrolTargeting = state.IsPatrolTargeting;
            _patrolCursorWorld = state.PatrolCursorWorld;
            _isSplitBrushActive = state.IsSplitBrushActive;
            _splitBrushLabel = state.SplitBrushLabel ?? string.Empty;
            _splitBrushCursorWorld = state.SplitBrushCursorWorld;
            _isCurvePaintActive = state.IsCurvePaintActive;
            _curveAwaitingFocus = state.CurveAwaitingFocus;
            _curvePointsWorld = state.CurvePointsWorld ?? Array.Empty<Vector2>();
            _curveFocusWorld = state.CurveFocusWorld;
            _curvePreviewSlots = state.CurvePreviewSlots ?? Array.Empty<Vector2>();
            _selectedSquadIds = state.SelectedSquadIds ?? Array.Empty<int>();
            _previewOrders = state.PreviewOrders ?? Array.Empty<PreviewOrderItem>();
        }

        bool active = _isBoxSelecting || _isPatrolTargeting || _isSplitBrushActive || _isCurvePaintActive || (_isRmbDragging && _previewOrders.Count > 0);
        if (active)
        {
            ZIndex = _isBoxSelecting ? RenderConstants.ZInteractionOverlay : RenderConstants.ZTacticalOverlay + 1;
            _wasActive = true;
            RedrawCount++;
            QueueRedraw();
        }
        else if (_wasActive)
        {
            _wasActive = false;
            RedrawCount++;
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        const float pxm = RenderConstants.PixelsPerMeter;

        if (_isRmbDragging)
        {
            var viewport = CommandGuideRenderer.VisibleRect(this, _cameraCenter, _zoom);
            float motion = Time.GetTicksMsec() * 0.001f * 27.0f;
            for (int i = 0; i < _previewOrders.Count; i++)
            {
                var item = _previewOrders[i];
                var target = item.TargetPos;
                float facing = item.TargetFacing;
                bool invalid = _world != null && !_world.IsPointTraversable(target);
                bool attack = item.GuideEnemyId >= 0 || item.GuideSiege;
                var color = (invalid || attack) ? CommandGuideRenderer.AttackInk : CommandGuideRenderer.Ink;
                bool isRally = item.Mode == "rally";
                var from = item.GuideOrigin;
                CommandGuideRenderer.DrawPath(this, new[] { from, target }, color, _zoom, viewport, motion);
                if (item.DragLineStart.IsFinite() && item.DragLineEnd.IsFinite() && item.DragLineStart.DistanceSquaredTo(item.DragLineEnd) > 0.5f)
                {
                    DrawLine(item.DragLineStart * pxm, item.DragLineEnd * pxm, new Color("#F2D27A", 0.78f), 2.4f / _zoom, true);
                }
                CommandGuideRenderer.DrawTarget(this, target, color, _zoom, 1.0f, invalid || attack, facing, !isRally);
                if (!item.PreviewValid) continue;

                if (item.WorldSlots != null)
                {
                    foreach (var slot in item.WorldSlots)
                    {
                        bool blocked = _world != null && !_world.IsPointTraversable(slot);
                        var ink = blocked ? new Color(CommandGuideRenderer.AttackInk, 0.5f) : CommandGuideRenderer.SlotInk;
                        DrawCircle(slot * pxm, 0.34f * pxm, ink, true, -1.0f, true);
                    }
                }
                else if (item.LocalSlots != null)
                {
                    foreach (var offset in item.LocalSlots)
                    {
                        var slot = target + offset.Rotated(facing);
                        bool blocked = _world != null && !_world.IsPointTraversable(slot);
                        var ink = blocked ? new Color(CommandGuideRenderer.AttackInk, 0.5f) : CommandGuideRenderer.SlotInk;
                        DrawCircle(slot * pxm, 0.34f * pxm, ink, true, -1.0f, true);
                    }
                }
            }
        }

        if (_isPatrolTargeting && _world != null && _selectedSquadIds.Count > 0)
        {
            var viewport = CommandGuideRenderer.VisibleRect(this, _cameraCenter, _zoom);
            float motion = Time.GetTicksMsec() * 0.001f * 27.0f;
            bool valid = _world.IsPointTraversable(_patrolCursorWorld, 0);
            var col = valid ? new Color(new Color("#5EA38C"), 0.92f) : CommandGuideRenderer.AttackInk;
            for (int i = 0; i < _selectedSquadIds.Count; i++)
            {
                var sq = _world.GetSquad(_selectedSquadIds[i]);
                if (sq == null) continue;
                var from = _world.GetSquadCentroid(sq.Id);
                CommandGuideRenderer.DrawPath(this, new[] { from, _patrolCursorWorld }, col, _zoom, viewport, motion);
            }
            CommandGuideRenderer.DrawTarget(this, _patrolCursorWorld, col, _zoom, 1.05f, !valid, 0.0f, false);
        }

        if (_isSplitBrushActive && _world != null && _selectedSquadIds.Count > 0 && !_isRmbDragging)
        {
            float invZ = 1.0f / _zoom;
            var curPx = _splitBrushCursorWorld * pxm;
            bool ok = _world.IsPointTraversable(_splitBrushCursorWorld, 0);
            var col = ok ? new Color("#E6B84C", 0.92f) : CommandGuideRenderer.AttackInk;
            DrawArc(curPx, 10.0f * invZ, 0.0f, Mathf.Tau, 24, col, 2.0f * invZ, true);
            var font = ThemeDB.FallbackFont;
            if (font != null && !string.IsNullOrEmpty(_splitBrushLabel))
            {
                DrawString(font, curPx + new Vector2(13.0f * invZ, 4.0f * invZ), $"右键抽调: {_splitBrushLabel}",
                    HorizontalAlignment.Left, -1, (int)Math.Clamp(12.0f * invZ, 10, 20), col);
            }
        }

        if (_isCurvePaintActive && _world != null)
        {
            float invZ = 1.0f / _zoom;
            var inkCol = new Color("#65B891", 0.92f);
            if (_curvePointsWorld.Length >= 2)
            {
                var ptsPx = new Vector2[_curvePointsWorld.Length];
                for (int i = 0; i < _curvePointsWorld.Length; i++) ptsPx[i] = _curvePointsWorld[i] * pxm;
                DrawPolyline(ptsPx, inkCol, 2.6f * invZ, true);
            }
            if (_curvePreviewSlots.Length > 0)
            {
                foreach (var s in _curvePreviewSlots)
                    DrawCircle(s * pxm, 0.34f * pxm, CommandGuideRenderer.SlotInk, true, -1.0f, true);
            }
            if (_curveAwaitingFocus && _curvePointsWorld.Length >= 2)
            {
                var mid = _curvePointsWorld[_curvePointsWorld.Length / 2];
                DrawLine(mid * pxm, _curveFocusWorld * pxm, new Color("#E6B84C", 0.85f), 2.0f * invZ, true);
                DrawArc(_curveFocusWorld * pxm, 9.0f * invZ, 0.0f, Mathf.Tau, 24, new Color("#E6B84C", 0.92f), 2.2f * invZ, true);
            }
            var font = ThemeDB.FallbackFont;
            if (font != null)
            {
                string tip = _curveAwaitingFocus ? "左键点击设定伏击/朝向焦点 (右键取消)" : "按住左键沿地形画出阵线/埋伏弧线 (Esc取消)";
                DrawString(font, _curveFocusWorld * pxm + new Vector2(14.0f * invZ, -10.0f * invZ), tip,
                    HorizontalAlignment.Left, -1, (int)Math.Clamp(12.0f * invZ, 10, 20), new Color("#F4E6C4", 0.96f));
            }
        }

        if (_isBoxSelecting)
        {
            var rPx = new Rect2(_selectionRectWorld.Position * pxm, _selectionRectWorld.Size * pxm);
            var fillCol = _isSoldierBox ? RenderConstants.ColorSoldierBoxFill : RenderConstants.ColorBoxFill;
            var borderCol = _isSoldierBox ? RenderConstants.ColorSoldierBoxBorder : RenderConstants.ColorBoxBorder;
            DrawRect(rPx, fillCol, true);
            DrawRect(rPx, borderCol, false, 1.6f);
        }
    }
}
