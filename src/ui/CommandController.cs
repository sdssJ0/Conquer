using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Render;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Dual-level player selection (Squad Select vs Soldier Micro), RMB click/drag orders,
/// formation density cycling, dynamic grouping, and RTwP shortcuts.
/// Ported from src/ui/command_controller.gd.
/// </summary>
public partial class CommandController : Node
{
    public event Action TogglePauseRequested;
    public event Action<float> SpeedSelected;
    public event Action ResetRequested;
    public event Action ToggleTerrainRequested;
    public event Action OpenMenuRequested;
    public event Action SelectNearestFortressRequested;
    public event Action<int, Vector2, Vector2> ArmyRadialRequested;
    public event Action<int, Vector2, Vector2> VillageRadialRequested;
    public event Action<int, Vector2, Vector2> DeserterRadialRequested;
    public event Action<int, Vector2, Vector2> OwnSquadRadialRequested;
    public event Action<string> TacticalHintRequested;
    public event Action<string, Vector2> OrderSoundRequested;

    public enum SelectionMode
    {
        Squad = 0,
        Soldier = 1,
    }

    public const float Pxm = RenderConstants.PixelsPerMeter;
    public const float DragThresholdPx = 6.0f;
    public const float RmbFormationDragPx = 12.0f;
    public const float MultiSquadGapM = 3.5f;

    public BattleWorld World;
    public Node2D Renderer;
    public Func<Vector2> CustomMouseWorldMetersProvider;
    public bool InputBlocked;

    public SelectionMode Mode = SelectionMode.Squad;
    public readonly List<int> SelectedSquadIds = new();
    public readonly List<int> SelectedSoldierIds = new();
    public int SelectedFortressId = -1;

    public bool IsBoxSelecting { get; private set; }
    public Rect2 SelectionRectWorld { get; private set; }
    public bool IsRmbDragging { get; private set; }
    public bool IsPatrolTargeting { get; private set; }

    public readonly record struct SplitBrushPreset(string Label, int Count, StringName FilterUnitType);
    public static readonly SplitBrushPreset[] SplitPresets =
    {
        new("抽调10人", 10, null),
        new("抽调15人", 15, null),
        new("抽调25人", 25, null),
        new("抽弓手×12", 12, UnitDefs.Archer),
        new("抽骑兵×10", 10, UnitDefs.Cavalry),
        new("抽步兵×15", 15, UnitDefs.Infantry),
    };

    public bool IsSplitBrushActive { get; private set; }
    public int SplitBrushPresetIndex { get; private set; } = 1;
    public string CurrentSplitBrushLabel => SplitPresets[SplitBrushPresetIndex].Label;

    public bool IsCurvePaintActive { get; private set; }
    private bool _curveDragging;
    private bool _curveAwaitingFocus;
    private readonly List<Vector2> _curvePoints = new();
    private Vector2 _curveFocusWorld;
    private Vector2[] _curvePreviewSlots = Array.Empty<Vector2>();

    private readonly List<int>[] _controlGroups = { new(), new(), new(), new() };

    private sealed class InternalPreviewOrder
    {
        public PreviewOrderItem Visual = new();
        public int SquadId = -1;
        public List<int> SquadIds;
        public List<int> SoldierIds;
        public bool IsDetach;
        public bool Append;
        public int ForcedCols = -1;
        public Dictionary<int, Vector2> AdaptedGoals;
    }

    private readonly List<InternalPreviewOrder> _previewOrders = new();
    private readonly List<PreviewOrderItem> _visualPreviews = new();
    private readonly InteractionState _interactionSnapshot = new();

    private bool _lmbDown;
    private bool _lmbSoldierMode;
    private Vector2 _lmbStartScreen;
    private Vector2 _lmbStartWorld;

    private Vector2 _rmbStartScreen;
    private Vector2 _rmbStartWorld;
    private Vector2 _rmbCurrentWorld;
    private bool _rmbAppendMode;
    private bool _rmbIsFormationDrag;
    private bool _rmbHoldFormationMode;
    private float _lastArmyRmbTime = -1000.0f;
    private int _lastArmyRmbSquadId = -1;
    private float _lastLmbClickTime = -1000.0f;
    private int _lastLmbSquadId = -1;

    public InteractionState BuildInteractionState()
    {
        _visualPreviews.Clear();
        for (int i = 0; i < _previewOrders.Count; i++) _visualPreviews.Add(_previewOrders[i].Visual);
        var hoveredSq = GetHoveredPlayerSquad();
        _interactionSnapshot.SelectedSquadIds = SelectedSquadIds;
        _interactionSnapshot.SelectedSoldierIds = SelectedSoldierIds;
        _interactionSnapshot.SelectedFortressId = SelectedFortressId;
        _interactionSnapshot.HoveredSquadId = hoveredSq?.Id ?? -1;
        _interactionSnapshot.IsBoxSelecting = IsBoxSelecting;
        _interactionSnapshot.IsSoldierBox = _lmbSoldierMode;
        _interactionSnapshot.SelectionRectWorld = SelectionRectWorld;
        _interactionSnapshot.IsRmbDragging = IsRmbDragging;
        _interactionSnapshot.IsPatrolTargeting = IsPatrolTargeting;
        _interactionSnapshot.PatrolCursorWorld = IsPatrolTargeting ? GetMouseWorldMeters() : Vector2.Zero;
        _interactionSnapshot.IsSplitBrushActive = IsSplitBrushActive;
        _interactionSnapshot.SplitBrushLabel = IsSplitBrushActive ? CurrentSplitBrushLabel : string.Empty;
        _interactionSnapshot.SplitBrushCursorWorld = IsSplitBrushActive ? GetMouseWorldMeters() : Vector2.Zero;
        _interactionSnapshot.IsCurvePaintActive = IsCurvePaintActive;
        _interactionSnapshot.CurveAwaitingFocus = _curveAwaitingFocus;
        _interactionSnapshot.CurvePointsWorld = IsCurvePaintActive && _curvePoints.Count > 0 ? _curvePoints.ToArray() : Array.Empty<Vector2>();
        _interactionSnapshot.CurveFocusWorld = _curveFocusWorld;
        _interactionSnapshot.CurvePreviewSlots = IsCurvePaintActive && _curveAwaitingFocus ? _curvePreviewSlots : Array.Empty<Vector2>();
        _interactionSnapshot.PreviewOrders = _visualPreviews;
        return _interactionSnapshot;
    }

    public void CancelPointerGestures()
    {
        _lmbDown = false;
        IsBoxSelecting = false;
        IsRmbDragging = false;
        _rmbIsFormationDrag = false;
        _rmbAppendMode = false;
        _rmbHoldFormationMode = false;
        IsPatrolTargeting = false;
        IsSplitBrushActive = false;
        CancelCurvePaint();
        _previewOrders.Clear();
    }

    private void CancelCurvePaint()
    {
        IsCurvePaintActive = false;
        _curveDragging = false;
        _curveAwaitingFocus = false;
        _curvePoints.Clear();
        _curvePreviewSlots = Array.Empty<Vector2>();
    }

    public void ClearSelection()
    {
        SelectedSquadIds.Clear();
        SelectedSoldierIds.Clear();
        SelectedFortressId = -1;
        CancelPointerGestures();
    }

    public void ClearFortressSelection() => SelectedFortressId = -1;

    public void SelectFortress(int fortressId)
    {
        SelectedSquadIds.Clear();
        SelectedSoldierIds.Clear();
        IsBoxSelecting = false;
        IsRmbDragging = false;
        IsPatrolTargeting = false;
        _previewOrders.Clear();
        SelectedFortressId = fortressId;
    }

    public void SelectSingle(int squadId)
    {
        SelectedSoldierIds.Clear();
        SelectedSquadIds.Clear();
        SelectedFortressId = -1;
        if (World == null || World.GetSquad(squadId) != null)
            SelectedSquadIds.Add(squadId);
    }

    public void SetSelectedSquads(IReadOnlyList<int> ids)
    {
        SelectedSoldierIds.Clear();
        SelectedSquadIds.Clear();
        SelectedFortressId = -1;
        foreach (int id in ids)
            if (!SelectedSquadIds.Contains(id)) SelectedSquadIds.Add(id);
    }

    public void SetSelectedSoldiers(IReadOnlyList<int> ids)
    {
        SelectedSquadIds.Clear();
        SelectedSoldierIds.Clear();
        SelectedFortressId = -1;
        foreach (int id in ids)
            if (!SelectedSoldierIds.Contains(id)) SelectedSoldierIds.Add(id);
    }

    public bool IsSoldierBoxMode() => _lmbSoldierMode;

    public void PruneInvalidSelections()
    {
        if (World == null) return;
        for (int i = SelectedSquadIds.Count - 1; i >= 0; i--)
        {
            int sqId = SelectedSquadIds[i];
            var sq = World.GetSquad(sqId);
            if (sq == null || sq.IsDeserter || sq.IsCourier || sq.IsGrainConvoy || World.GetSquadAliveCount(sqId) == 0)
                SelectedSquadIds.RemoveAt(i);
        }
        var k = World.Kernel;
        int n = k.SoldierCount;
        for (int i = SelectedSoldierIds.Count - 1; i >= 0; i--)
        {
            int sid = SelectedSoldierIds[i];
            if ((uint)sid >= (uint)n || k.AliveArr[sid] == 0)
                SelectedSoldierIds.RemoveAt(i);
        }
        if (SelectedFortressId != -1)
        {
            var f = World.Fortresses?.GetFortress(SelectedFortressId);
            if (f == null || f.OwnerFaction != 0) SelectedFortressId = -1;
        }
    }

    public Vector2 GetMouseWorldMeters() =>
        CustomMouseWorldMetersProvider != null
            ? CustomMouseWorldMetersProvider()
            : (Renderer != null ? Renderer.GetGlobalMousePosition() / Pxm : Vector2.Zero);

    public Squad GetHoveredPlayerSquad()
    {
        if (World == null || Renderer == null || InputBlocked || _lmbDown || IsRmbDragging) return null;
        var vp = GetViewport();
        if (vp == null || vp.GuiGetHoveredControl() != null || !vp.GetVisibleRect().HasPoint(vp.GetMousePosition()))
            return null;
        return World.GetSquad(PickPlayerSquadAt(GetMouseWorldMeters(), 2.4f));
    }

    public override void _Input(InputEvent @event)
    {
        // Anti-stuck safety net: if player starts dragging on the battlefield and releases over HUD/minimap,
        // GUI eats the release before _UnhandledInput — catch release here so box-select & formation drag NEVER stick!
        if (World == null || Renderer == null || InputBlocked) return;
        if (@event is InputEventMouseButton mb && !mb.Pressed)
        {
            var vp = GetViewport();
            bool overGui = vp != null && vp.GuiGetHoveredControl() != null;
            if (!overGui) return; // normal battlefield release handled cleanly by _UnhandledInput

            if (mb.ButtonIndex == MouseButton.Left && _lmbDown)
            {
                FinishLmb(mb.ShiftPressed, _lmbSoldierMode || mb.AltPressed);
                _lmbDown = false;
                IsBoxSelecting = false;
            }
            else if (mb.ButtonIndex == MouseButton.Right && IsRmbDragging)
            {
                IsRmbDragging = false;
                _rmbIsFormationDrag = false;
                _rmbAppendMode = false;
                _previewOrders.Clear();
            }
            else if (mb.ButtonIndex == MouseButton.Left && _curveDragging)
            {
                _curveDragging = false;
            }
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (World == null || Renderer == null) return;
        if (InputBlocked)
        {
            if (@event is InputEventKey bk && bk.Pressed && !bk.Echo && bk.Keycode == Key.Escape)
                OpenMenuRequested?.Invoke();
            return;
        }
        if (@event is InputEventKey keyEv)
        {
            if (keyEv.Pressed && !keyEv.Echo) HandleKey(keyEv);
            return;
        }
        if (@event is InputEventMouseButton mb)
        {
            if (IsCurvePaintActive)
            {
                if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
                {
                    CancelCurvePaint();
                    GetViewport().SetInputAsHandled();
                    return;
                }
                if (mb.ButtonIndex == MouseButton.Left)
                {
                    var wPos = GetMouseWorldMeters();
                    if (!_curveAwaitingFocus)
                    {
                        if (mb.Pressed)
                        {
                            _curveDragging = true;
                            _curvePoints.Clear();
                            _curvePoints.Add(wPos);
                        }
                        else if (_curveDragging)
                        {
                            _curveDragging = false;
                            if (_curvePoints.Count > 0 && _curvePoints[^1].DistanceTo(wPos) > 0.6f)
                                _curvePoints.Add(wPos);
                            if (_curvePoints.Count >= 2)
                            {
                                _curveAwaitingFocus = true;
                                _curveFocusWorld = wPos;
                                RefreshCurvePreview();
                                TacticalHintRequested?.Invoke("画阵：左键点击伏击朝向焦点（右键取消）");
                            }
                            else _curvePoints.Clear();
                        }
                    }
                    else if (mb.Pressed)
                    {
                        _curveFocusWorld = wPos;
                        CommitCurvePaint();
                    }
                    GetViewport().SetInputAsHandled();
                    return;
                }
            }
            if (IsPatrolTargeting)
            {
                if (mb.Pressed && mb.ButtonIndex == MouseButton.Left)
                {
                    CommitPatrolAt(GetMouseWorldMeters(), mb.ShiftPressed || Input.IsKeyPressed(Key.Shift));
                    GetViewport().SetInputAsHandled();
                }
                else if (mb.Pressed && mb.ButtonIndex == MouseButton.Right)
                {
                    IsPatrolTargeting = false;
                    GetViewport().SetInputAsHandled();
                }
                return;
            }
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    _lmbDown = true;
                    _lmbSoldierMode = Mode == SelectionMode.Soldier || mb.AltPressed || Input.IsKeyPressed(Key.Alt);
                    _lmbStartScreen = mb.Position;
                    _lmbStartWorld = GetMouseWorldMeters();
                    IsBoxSelecting = false;
                }
                else
                {
                    if (_lmbDown) FinishLmb(mb.ShiftPressed, _lmbSoldierMode || mb.AltPressed);
                    _lmbDown = false;
                    IsBoxSelecting = false;
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                if (mb.Pressed)
                {
                    PruneInvalidSelections();
                    var worldClick = GetMouseWorldMeters();
                    if (SelectedSquadIds.Count > 0 || SelectedSoldierIds.Count > 0)
                    {
                        IsRmbDragging = true;
                        _rmbIsFormationDrag = false;
                        _rmbAppendMode = mb.ShiftPressed || Input.IsKeyPressed(Key.Shift);
                        _rmbHoldFormationMode = mb.AltPressed || Input.IsKeyPressed(Key.Alt);
                        _rmbStartScreen = mb.Position;
                        _rmbStartWorld = worldClick;
                        _rmbCurrentWorld = _rmbStartWorld;
                        RebuildPreviewOrders();
                    }
                    else
                    {
                        int hitDeserter = PickOwnDeserterSquadAt(worldClick, 3.2f);
                        var hitVillage = World.Villages?.PickVillageAt(World, worldClick, 0.2f);
                        int hitSq = PickNonPlayerSquadAt(worldClick, 2.8f);
                        var hitSqObj = hitSq >= 0 ? World.GetSquad(hitSq) : null;
                        int hitOwn = PickPlayerSquadAt(worldClick, 2.2f);
                        if (hitDeserter >= 0 && DeserterRadialRequested != null)
                        {
                            DeserterRadialRequested.Invoke(hitDeserter, worldClick, mb.Position);
                            GetViewport().SetInputAsHandled();
                        }
                        else if (hitSqObj != null && !FactionDefs.IsNonCombatant(hitSqObj.Faction))
                        {
                            ArmyRadialRequested?.Invoke(hitSq, worldClick, mb.Position);
                            GetViewport().SetInputAsHandled();
                        }
                        else if (hitVillage != null)
                        {
                            VillageRadialRequested?.Invoke(hitVillage.Id, worldClick, mb.Position);
                            GetViewport().SetInputAsHandled();
                        }
                        else if (hitOwn >= 0 && OwnSquadRadialRequested != null)
                        {
                            SelectSingle(hitOwn);
                            OwnSquadRadialRequested.Invoke(hitOwn, worldClick, mb.Position);
                            GetViewport().SetInputAsHandled();
                        }
                    }
                }
                else if (IsRmbDragging)
                {
                    _rmbAppendMode = _rmbAppendMode || mb.ShiftPressed;
                    _rmbHoldFormationMode = _rmbHoldFormationMode || mb.AltPressed || Input.IsKeyPressed(Key.Alt);
                    _rmbCurrentWorld = GetMouseWorldMeters();
                    if (!_rmbIsFormationDrag && mb.Position.DistanceTo(_rmbStartScreen) >= RmbFormationDragPx)
                        _rmbIsFormationDrag = true;

                    bool handledSpecial = false;
                    if (IsSplitBrushActive && SelectedSquadIds.Count > 0)
                    {
                        CommitSplitBrushOrder();
                        handledSpecial = true;
                    }
                    else if (!_rmbIsFormationDrag && !_rmbAppendMode)
                    {
                        bool altHeld = mb.AltPressed || Input.IsKeyPressed(Key.Alt);
                        int hitDeserter = PickOwnDeserterSquadAt(_rmbStartWorld, 3.2f);
                        int hitSq = PickNonPlayerSquadAt(_rmbStartWorld, 2.8f);
                        var targetSq = hitSq >= 0 ? World.GetSquad(hitSq) : null;
                        var hitVillage = World.Villages?.PickVillageAt(World, _rmbStartWorld, 0.2f);
                        // Tighten own-squad pick radius when troops are already selected to prevent accidental popups during battle!
                        int hitOwn = PickPlayerSquadAt(_rmbStartWorld, altHeld ? 2.4f : 1.45f);

                        if (hitDeserter >= 0 && DeserterRadialRequested != null)
                        {
                            DeserterRadialRequested.Invoke(hitDeserter, _rmbStartWorld, mb.Position);
                            handledSpecial = true;
                        }
                        else if (targetSq != null && !FactionDefs.IsNonCombatant(targetSq.Faction) && ArmyRadialRequested != null)
                        {
                            // Zero-friction RTS combat: plain RMB on Hostile enemy = instant Attack!
                            // Alt+RMB on Hostile enemy OR plain RMB on Neutral/Truce/Allied = Diplomacy Radial Menu!
                            bool isHostile = World.Diplomacy.IsHostile(FactionDefs.Player, targetSq.Faction);
                            if (altHeld || !isHostile)
                            {
                                ArmyRadialRequested.Invoke(hitSq, _rmbStartWorld, mb.Position);
                                handledSpecial = true;
                            }
                        }
                        else if (hitVillage != null && VillageRadialRequested != null)
                        {
                            VillageRadialRequested.Invoke(hitVillage.Id, _rmbStartWorld, mb.Position);
                            handledSpecial = true;
                        }
                        else if (hitOwn >= 0 && SelectedSquadIds.Contains(hitOwn) && OwnSquadRadialRequested != null
                            && (altHeld || SelectedSquadIds.Count == 1))
                        {
                            OwnSquadRadialRequested.Invoke(hitOwn, _rmbStartWorld, mb.Position);
                            handledSpecial = true;
                        }
                    }

                    if (!handledSpecial)
                    {
                        RebuildPreviewOrders();
                        CommitPreviewOrders();
                    }
                    IsRmbDragging = false;
                    _rmbIsFormationDrag = false;
                    _rmbAppendMode = false;
                    _rmbHoldFormationMode = false;
                    _previewOrders.Clear();
                }
            }
        }
        else if (@event is InputEventMouseMotion mm)
        {
            if (IsCurvePaintActive)
            {
                var wPos = GetMouseWorldMeters();
                if (_curveDragging)
                {
                    if (_curvePoints.Count == 0 || _curvePoints[^1].DistanceTo(wPos) >= 2.2f)
                        _curvePoints.Add(wPos);
                }
                else if (_curveAwaitingFocus)
                {
                    _curveFocusWorld = wPos;
                    RefreshCurvePreview();
                }
                return;
            }
            if (_lmbDown)
            {
                _lmbSoldierMode = Mode == SelectionMode.Soldier || Input.IsKeyPressed(Key.Alt);
                if (!IsBoxSelecting && mm.Position.DistanceTo(_lmbStartScreen) >= DragThresholdPx)
                    IsBoxSelecting = true;
                if (IsBoxSelecting)
                    SelectionRectWorld = MakeRect(_lmbStartWorld, GetMouseWorldMeters());
            }
            if (IsRmbDragging)
            {
                if (!_rmbIsFormationDrag && mm.Position.DistanceTo(_rmbStartScreen) >= RmbFormationDragPx)
                    _rmbIsFormationDrag = true;
                _rmbCurrentWorld = GetMouseWorldMeters();
                RebuildPreviewOrders();
            }
        }
    }

    private void HandleKey(InputEventKey keyEv)
    {
        PruneInvalidSelections();
        var keycode = keyEv.Keycode;
        bool ctrl = keyEv.CtrlPressed;
        bool alt = keyEv.AltPressed;
        bool shift = keyEv.ShiftPressed;

        if (ctrl || alt)
        {
            int grpIdx = keycode switch
            {
                Key.Key1 => 0,
                Key.Key2 => 1,
                Key.Key3 => 2,
                Key.Key4 => 3,
                _ => -1,
            };
            if (grpIdx >= 0)
            {
                if (ctrl) AssignControlGroup(grpIdx);
                else SelectControlGroup(grpIdx);
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        switch (keycode)
        {
            case Key.Space: TogglePauseRequested?.Invoke(); break;
            case Key.Key1: SpeedSelected?.Invoke(0.5f); break;
            case Key.Key2: SpeedSelected?.Invoke(1.0f); break;
            case Key.Key3: SpeedSelected?.Invoke(2.0f); break;
            case Key.R:
                if (ctrl) ResetRequested?.Invoke();
                else TacticalHintRequested?.Invoke("防误触保护：按 Ctrl+R 重新开始本局");
                break;
            case Key.T:
                if (ctrl) ToggleTerrainRequested?.Invoke();
                else TacticalHintRequested?.Invoke("防误触保护：按 Ctrl+T 切换地图");
                break;
            case Key.Tab:
                ActionToggleSelectionMode();
                GetViewport().SetInputAsHandled();
                break;
            case Key.Escape:
                if (IsCurvePaintActive)
                    CancelCurvePaint();
                else if (IsSplitBrushActive)
                    IsSplitBrushActive = false;
                else if (IsPatrolTargeting)
                    IsPatrolTargeting = false;
                else if (SelectedFortressId != -1 || SelectedSquadIds.Count > 0 || SelectedSoldierIds.Count > 0 || IsRmbDragging)
                    ClearSelection();
                else
                    OpenMenuRequested?.Invoke();
                break;
            case Key.P: ActionBeginPatrol(); break;
            case Key.H: ActionGuardSelected(); break;
            case Key.Z: ActionRestSelected(); break;
            case Key.C: ActionStopSelected(); break;
            case Key.K: ActionTriggerGeneralWarcry(); break;
            case Key.F: SelectNearestFortressRequested?.Invoke(); break;
            case Key.B: ActionQuickReinforce(); break;
            case Key.Q: ActionDensityTighter(); break;
            case Key.E: ActionDensityLooser(); break;
            case Key.G: ActionFormSquadInPlace(); break;
            case Key.X: ActionSplitSelected(); break;
            case Key.M: ActionMergeSelected(); break;
            case Key.L: ActionDeployLadders(); break;
            case Key.U:
                if (shift) ActionCycleSplitBrushPreset(1);
                else ActionToggleSplitBrush();
                break;
            case Key.Y: ActionToggleCurvePaint(); break;
            case Key.N: ActionToggleScout(); break;
            case Key.J: ActionToggleCampSleep(); break;
            case Key.O: ActionCycleDetachedStance(); break;
        }
    }

    public void AssignControlGroup(int idx)
    {
        if ((uint)idx >= (uint)_controlGroups.Length) return;
        PruneInvalidSelections();
        _controlGroups[idx].Clear();
        _controlGroups[idx].AddRange(SelectedSquadIds);
        if (_controlGroups[idx].Count > 0)
            TacticalHintRequested?.Invoke($"已将 {_controlGroups[idx].Count} 支部队编为第 {idx + 1} 编组 (Alt+{idx + 1} 呼出)");
    }

    public void SelectControlGroup(int idx)
    {
        if ((uint)idx >= (uint)_controlGroups.Length || World == null) return;
        var grp = _controlGroups[idx];
        var live = new List<int>(grp.Count);
        foreach (int id in grp)
        {
            var sq = World.GetSquad(id);
            if (sq != null && sq.Faction == 0 && !sq.IsDeserter && World.GetSquadAliveCount(id) > 0)
                live.Add(id);
        }
        grp.Clear();
        grp.AddRange(live);
        if (live.Count > 0)
        {
            Mode = SelectionMode.Squad;
            SetSelectedSquads(live);
        }
    }

    public int GetControlGroupCount(int idx)
    {
        if ((uint)idx >= (uint)_controlGroups.Length || World == null) return 0;
        int cnt = 0;
        foreach (int id in _controlGroups[idx])
        {
            var sq = World.GetSquad(id);
            if (sq != null && sq.Faction == 0 && !sq.IsDeserter && World.GetSquadAliveCount(id) > 0) cnt++;
        }
        return cnt;
    }

    public void ActionToggleSplitBrush()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) { IsSplitBrushActive = false; return; }
        IsSplitBrushActive = !IsSplitBrushActive;
        if (IsSplitBrushActive)
        {
            CancelCurvePaint();
            IsPatrolTargeting = false;
            TacticalHintRequested?.Invoke($"分兵派驻已开启 [{CurrentSplitBrushLabel}]：右键点击/拖拽直派分队（Shift+U 切换档位，Esc 退出）");
        }
    }

    public void ActionCycleSplitBrushPreset(int delta = 1)
    {
        SplitBrushPresetIndex = Mathf.PosMod(SplitBrushPresetIndex + delta, SplitPresets.Length);
        IsSplitBrushActive = true;
        CancelCurvePaint();
        IsPatrolTargeting = false;
        TacticalHintRequested?.Invoke($"分兵档位：{CurrentSplitBrushLabel}（右键派驻）");
    }

    public void ActionSplitByArm()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) return;
        var res = FormationPresets.SplitByUnitType(World, SelectedSquadIds);
        if (res.Count > 0)
        {
            SetSelectedSquads(res);
            TacticalHintRequested?.Invoke($"已按兵种拆编为 {res.Count} 支纯兵种部队");
        }
    }

    public void ActionToggleCurvePaint()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) { CancelCurvePaint(); return; }
        if (IsCurvePaintActive)
        {
            CancelCurvePaint();
            return;
        }
        IsSplitBrushActive = false;
        IsPatrolTargeting = false;
        IsRmbDragging = false;
        _previewOrders.Clear();
        IsCurvePaintActive = true;
        _curveDragging = false;
        _curveAwaitingFocus = false;
        _curvePoints.Clear();
        _curvePreviewSlots = Array.Empty<Vector2>();
        TacticalHintRequested?.Invoke("弧线埋伏画笔：左键拖拽画出地形阵线，松手后再点朝向焦点（右键取消）");
    }

    private void RefreshCurvePreview()
    {
        if (!IsCurvePaintActive || !_curveAwaitingFocus || _curvePoints.Count < 2 || World == null)
        {
            _curvePreviewSlots = Array.Empty<Vector2>();
            return;
        }
        int totalAlive = 0;
        float spacing = 1.55f;
        foreach (int sqId in SelectedSquadIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq == null || sq.Faction != 0 || sq.IsDeserter) continue;
            totalAlive += World.GetSquadAliveCount(sqId);
            spacing = sq.Spacing;
        }
        if (totalAlive <= 0) { _curvePreviewSlots = Array.Empty<Vector2>(); return; }
        var res = FormationPresets.BuildCurveSlots(World, _curvePoints, totalAlive, spacing, _curveFocusWorld);
        _curvePreviewSlots = res.Valid ? res.WorldSlots : Array.Empty<Vector2>();
    }

    private void CommitCurvePaint()
    {
        if (World != null && SelectedSquadIds.Count > 0 && _curvePoints.Count >= 2)
        {
            if (FormationPresets.DeployCurveAmbush(World, SelectedSquadIds, _curvePoints, _curveFocusWorld))
            {
                foreach (int sqId in SelectedSquadIds) StampGuide(sqId);
                TacticalHintRequested?.Invoke("部队已沿弧线展开并进入警戒伏击姿态");
            }
        }
        CancelCurvePaint();
    }

    private void CommitSplitBrushOrder()
    {
        if (World == null || SelectedSquadIds.Count == 0) return;
        var preset = SplitPresets[SplitBrushPresetIndex];
        Vector2 targetPos = _rmbStartWorld;
        float facing = 0.0f;
        int? forcedCols = null;
        bool forceForm = false;

        var avgOrigin = Vector2.Zero;
        int oCnt = 0;
        foreach (int sqId in SelectedSquadIds)
        {
            avgOrigin += World.GetSquadCentroid(sqId);
            oCnt++;
        }
        if (oCnt > 0) avgOrigin /= oCnt;

        if (_rmbIsFormationDrag && _rmbCurrentWorld.DistanceTo(_rmbStartWorld) >= 1.5f)
        {
            var dragVec = _rmbCurrentWorld - _rmbStartWorld;
            float lineW = dragVec.Length();
            targetPos = (_rmbStartWorld + _rmbCurrentWorld) * 0.5f;
            var rightDir = dragVec / lineW;
            var fwdDir = new Vector2(rightDir.Y, -rightDir.X);
            if (fwdDir.Dot(targetPos - avgOrigin) < 0.0f) fwdDir = -fwdDir;
            facing = fwdDir.Angle();
            forcedCols = FormationPresets.ComputeColsForLineWidth(preset.Count, 1.5f, lineW);
            forceForm = true;
        }
        else
        {
            var toDest = targetPos - avgOrigin;
            facing = toDest.LengthSquared() > 0.04f ? toDest.Angle() : 0.0f;
        }

        int deployedId = FormationPresets.ExtractAndDeploySubSquad(
            World, SelectedSquadIds, preset.Count, preset.FilterUnitType, targetPos, facing, forcedCols, forceForm);
        if (deployedId >= 0)
        {
            StampGuide(deployedId);
            TacticalHintRequested?.Invoke($"已抽调分队（{preset.Label}）前往指定阵位");
        }
        else
        {
            TacticalHintRequested?.Invoke($"当前选中部队无可抽调的兵员（{preset.Label}）");
        }
        PruneInvalidSelections();
    }

    public void ActionApplyFormationPreset(ArmyFormationPreset preset)
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0 || World == null) return;
        var center = Vector2.Zero;
        var dirSum = Vector2.Zero;
        int cnt = 0;
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq == null || sq.Faction != 0 || sq.IsDeserter) continue;
            center += World.GetSquadCentroid(id);
            dirSum += Vector2.FromAngle(sq.AnchorFacing);
            cnt++;
        }
        if (cnt == 0) return;
        center /= cnt;
        float facing = dirSum.LengthSquared() > 0.01f ? dirSum.Angle() : 0.0f;
        var result = FormationPresets.DeployArmyPreset(World, SelectedSquadIds, preset, center, facing);
        if (result.Count > 0)
        {
            SetSelectedSquads(result);
            foreach (int id in result) StampGuide(id);
            TacticalHintRequested?.Invoke($"已整编为【{FormationPresets.PresetNameCn(preset)}】");
        }
    }

    public void ActionToggleSkirmish()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) return;
        bool anyOff = false;
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq != null && sq.Faction == 0 && sq.TacticalRole != SquadTacticalRole.Skirmish) { anyOff = true; break; }
        }
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq == null || sq.Faction != 0 || sq.IsDeserter) continue;
            sq.TacticalRole = anyOff ? SquadTacticalRole.Skirmish : SquadTacticalRole.Standard;
        }
        TacticalHintRequested?.Invoke(anyOff ? "已开启【游射】职责（弓手遇敌自动后撤保持射距）" : "已取消【游射】职责");
    }

    public void ActionToggleProvost()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) return;
        bool anyOff = false;
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq != null && sq.Faction == 0 && sq.TacticalRole != SquadTacticalRole.Provost) { anyOff = true; break; }
        }
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq == null || sq.Faction != 0 || sq.IsDeserter) continue;
            sq.TacticalRole = anyOff ? SquadTacticalRole.Provost : SquadTacticalRole.Standard;
        }
        TacticalHintRequested?.Invoke(anyOff ? "已指定【督战队】（自动追捕我军逃兵按军法处置）" : "已取消【督战队】职责");
    }

    public void ActionToggleScout()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) return;
        bool anyOff = false;
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq != null && sq.Faction == 0 && !sq.IsBaggageTrain && sq.TacticalRole != SquadTacticalRole.Scout) { anyOff = true; break; }
        }
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq == null || sq.Faction != 0 || sq.IsDeserter || sq.IsBaggageTrain) continue;
            if (anyOff)
            {
                if (sq.IsSleeping) FieldOrders.WakeFromSleep(World, sq, panicked: false);
                FieldOrders.ClearStandingOrder(sq);
                sq.AttackId = -1;
                sq.NextOrderScan = 0.0f;
                sq.ScoutHeading = Vector2.FromAngle(sq.AnchorFacing);
            }
            sq.TacticalRole = anyOff ? SquadTacticalRole.Scout : SquadTacticalRole.Standard;
        }
        TacticalHintRequested?.Invoke(anyOff ? "已派往【探索探图】（自动开灰雾探路，遇敌主动避战疾撤以保全实力）" : "已取消【探索探图】任务");
    }

    public void ActionToggleCampSleep()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) return;
        bool anySleeping = false;
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq != null && sq.Faction == 0 && sq.IsSleeping) { anySleeping = true; break; }
        }
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq == null || sq.Faction != 0 || sq.IsDeserter) continue;
            if (anySleeping) FieldOrders.WakeFromSleep(World, sq, panicked: false);
            else FieldOrders.StartCampSleep(World, sq, spawnSentry: false);
        }
        if (anySleeping)
            TacticalHintRequested?.Invoke("部队已拔营苏醒");
        else
            TacticalHintRequested?.Invoke("部队已扎营休眠（视野缩至8m，快速恢复心神与体力）");
        OrderSoundRequested?.Invoke("camp", World.GetPlayerArmyCenter());
    }

    public void ActionCycleDetachedStance()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0 || World == null) return;
        DetachedStance next = DetachedStance.HoldToDeath;
        var first = World.GetSquad(SelectedSquadIds[0]);
        if (first != null)
            next = (DetachedStance)(((int)first.DetachedOrder + 1) % 3);
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq == null || sq.Faction != 0 || sq.IsDeserter || sq.IsCourier) continue;
            sq.DetachedOrder = next;
        }
        string desc = next switch
        {
            DetachedStance.RetreatIfOutnumbered => "外派遇敌众我寡(≥1.4×)自动报信并撤向主帅",
            DetachedStance.SilentAmbush => "外派静默潜伏，待敌贴脸(≤11m)暴起伏击震慑",
            _ => "外派遇敌就地结阵迎击并派传令兵急报",
        };
        TacticalHintRequested?.Invoke($"临行军令已切换为【{CourierSystem.StanceNameCn(next)}】：{desc}（快捷键 O）");
        OrderSoundRequested?.Invoke("ui", World.GetPlayerArmyCenter());
    }

    public void ActionChaseDeserter(int deserterSquadId, bool execute)
    {
        PruneInvalidSelections();
        if (World == null) return;
        var des = World.GetSquad(deserterSquadId);
        if (des == null || !des.IsDeserter) return;

        var chasers = new List<int>();
        foreach (int id in SelectedSquadIds)
        {
            var sq = World.GetSquad(id);
            if (sq != null && sq.Faction == 0 && !sq.IsDeserter && World.GetSquadAliveCount(id) > 0)
                chasers.Add(id);
        }
        if (chasers.Count == 0)
        {
            // Pick nearest loyal player squad automatically if none selected
            int bestId = -1;
            float bestSq = float.PositiveInfinity;
            var dPos = World.GetSquadCentroid(deserterSquadId);
            foreach (var sq in World.Squads)
            {
                if (sq.Faction != 0 || sq.IsDeserter || sq.IsCourier || sq.IsGrainConvoy || sq.IsBaggageTrain || sq.IsSleeping || World.GetSquadAliveCount(sq.Id) <= 0) continue;
                float d2 = World.GetSquadCentroid(sq.Id).DistanceSquaredTo(dPos);
                if (d2 < bestSq) { bestSq = d2; bestId = sq.Id; }
            }
            if (bestId >= 0) chasers.Add(bestId);
        }
        foreach (int cid in chasers)
        {
            var sq = World.GetSquad(cid);
            if (sq == null) continue;
            if (sq.IsSleeping) FieldOrders.WakeFromSleep(World, sq, panicked: false);
            sq.ChaseDeserterSquadId = deserterSquadId;
            sq.ChaseDeserterExecute = execute;
            var dPos = World.GetSquadCentroid(deserterSquadId);
            World.IssueSquadMoveOrder(sq.Id, dPos, (dPos - sq.AnchorPos).Angle(), forceMarch: true, append: false, rallyMode: true);
            StampGuide(sq.Id);
        }
        if (chasers.Count > 0)
            TacticalHintRequested?.Invoke(execute ? "已派队全速追捕逃兵——擒获后就地正法！" : "已派队追捕逃兵——擒获后押回归队");
    }

    public void ActionToggleSelectionMode()
    {
        Mode = Mode == SelectionMode.Squad ? SelectionMode.Soldier : SelectionMode.Squad;
        IsRmbDragging = false;
        _previewOrders.Clear();
    }

    public void ActionDensityTighter()
    {
        PruneInvalidSelections();
        foreach (int sqId in SelectedSquadIds) World.CycleSquadDensity(sqId, -1);
        if (IsRmbDragging) RebuildPreviewOrders();
    }

    public void ActionDensityLooser()
    {
        PruneInvalidSelections();
        foreach (int sqId in SelectedSquadIds) World.CycleSquadDensity(sqId, 1);
        if (IsRmbDragging) RebuildPreviewOrders();
    }

    public void ActionDeployLadders()
    {
        PruneInvalidSelections();
        foreach (int sqId in SelectedSquadIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq != null && sq.Faction == 0) World.DeployLadderForSquad(sqId);
        }
    }

    public void ActionBeginPatrol()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) { IsPatrolTargeting = false; return; }
        IsPatrolTargeting = !IsPatrolTargeting;
        IsRmbDragging = false;
        _previewOrders.Clear();
    }

    private void CommitPatrolAt(Vector2 targetPos, bool append)
    {
        PruneInvalidSelections();
        IsPatrolTargeting = false;
        foreach (int sqId in SelectedSquadIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq == null || sq.Faction != 0) continue;
            FieldOrders.StartPatrol(World, sq, targetPos, append);
            StampGuide(sq.Id);
        }
    }

    public void ActionGuardSelected()
    {
        PruneInvalidSelections();
        IsPatrolTargeting = false;
        foreach (int sqId in SelectedSquadIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq == null || sq.Faction != 0) continue;
            FieldOrders.StartGuard(World, sq);
            StampGuide(sq.Id);
        }
    }

    public void ActionRestSelected()
    {
        PruneInvalidSelections();
        IsPatrolTargeting = false;
        foreach (int sqId in SelectedSquadIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq == null || sq.Faction != 0) continue;
            FieldOrders.StartRest(World, sq);
            StampGuide(sq.Id);
        }
    }

    public void ActionStopSelected()
    {
        PruneInvalidSelections();
        IsPatrolTargeting = false;
        foreach (int sqId in SelectedSquadIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq == null || sq.Faction != 0) continue;
            FieldOrders.Stop(World, sq);
        }
    }

    public void ActionTriggerGeneralWarcry()
    {
        PruneInvalidSelections();
        if (World == null) return;
        bool triggered = false;
        foreach (int sid in SelectedSoldierIds)
        {
            var gen = World.Generals.GetGeneralBySoldierId(sid);
            if (gen != null && gen.Faction == 0 && World.Generals.TriggerWarcry(World, gen))
                triggered = true;
        }
        if (!triggered)
        {
            foreach (int sqId in SelectedSquadIds)
            {
                var sq = World.GetSquad(sqId);
                var gen = World.Generals.GetSquadGeneral(sq);
                if (gen != null && gen.Faction == 0 && World.Generals.TriggerWarcry(World, gen))
                    triggered = true;
            }
        }
        if (!triggered)
        {
            foreach (var gen in World.Generals.Generals)
                if (gen.Faction == 0 && World.Generals.TriggerWarcry(World, gen)) break;
        }
    }

    public void ActionFormSquadInPlace()
    {
        PruneInvalidSelections();
        if (SelectedSoldierIds.Count == 0) return;
        int newSqId = World.DetachSoldiersToNewSquad(SelectedSoldierIds, Vector2.Zero, 0.0f, false);
        if (newSqId != -1)
        {
            SelectSingle(newSqId);
            IsRmbDragging = false;
            _previewOrders.Clear();
        }
    }

    public void ActionSplitSelected()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count == 0) return;
        var currentIds = new List<int>(SelectedSquadIds);
        var nextSelected = new List<int>();
        foreach (int sqId in currentIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq == null || sq.Faction != 0) continue;
            foreach (int resId in World.SplitSquadHalf(sqId))
                if (!nextSelected.Contains(resId)) nextSelected.Add(resId);
        }
        if (nextSelected.Count > 0)
        {
            SetSelectedSquads(nextSelected);
            IsRmbDragging = false;
            _previewOrders.Clear();
        }
    }

    public void ActionMergeSelected()
    {
        PruneInvalidSelections();
        if (SelectedSquadIds.Count < 2) return;
        var playerIds = new List<int>();
        foreach (int sqId in SelectedSquadIds)
        {
            var sq = World.GetSquad(sqId);
            if (sq != null && sq.Faction == 0 && World.GetSquadAliveCount(sqId) > 0) playerIds.Add(sqId);
        }
        if (playerIds.Count < 2) return;
        int mergedId = World.MergeSquads(playerIds);
        if (mergedId != -1)
        {
            SelectSingle(mergedId);
            IsRmbDragging = false;
            _previewOrders.Clear();
        }
    }

    public void ActionSelectAllPlayerSquads()
    {
        if (World == null) return;
        var allIds = new List<int>();
        foreach (var sq in World.Squads)
            if (sq.Faction == 0 && !sq.IsDeserter && !sq.IsCourier && !sq.IsGrainConvoy && !sq.IsBaggageTrain && World.GetSquadAliveCount(sq.Id) > 0) allIds.Add(sq.Id);
        Mode = SelectionMode.Squad;
        SetSelectedSquads(allIds);
    }

    public int ActionSelectNearestFriendlyFortress(Vector2 refPos)
    {
        if (World?.Fortresses == null) return -1;
        int bestId = -1;
        float bestDSq = float.PositiveInfinity;
        foreach (var f in World.Fortresses.Fortresses)
        {
            if (f.OwnerFaction != 0) continue;
            float dSq = f.KeepPos.DistanceSquaredTo(refPos);
            if (dSq < bestDSq) { bestDSq = dSq; bestId = f.Id; }
        }
        if (bestId != -1) SelectFortress(bestId);
        return bestId;
    }

    public LogisticsSystem.ActionResult ActionQuickReinforce()
    {
        if (World?.Fortresses == null || World.Logistics == null)
            return new LogisticsSystem.ActionResult { Ok = false, Reason = "后勤系统未就绪" };
        if (SelectedFortressId != -1)
            return World.Logistics.ReinforceNearbySquads(World, SelectedFortressId);
        if (SelectedSquadIds.Count > 0)
        {
            foreach (int sqId in SelectedSquadIds)
            {
                var c = World.GetSquadCentroid(sqId);
                var f = World.Fortresses.IsPointInFriendlySupply(c, 0);
                if (f != null) return World.Logistics.ReinforceNearbySquads(World, f.Id, SelectedSquadIds);
            }
        }
        foreach (var f in World.Fortresses.Fortresses)
        {
            if (f.OwnerFaction != 0) continue;
            var res = World.Logistics.ReinforceNearbySquads(World, f.Id);
            if (res.Ok) return res;
        }
        return new LogisticsSystem.ActionResult { Ok = false, Reason = "附近无残缺编制或不在补给圈内" };
    }

    private void FinishLmb(bool additive, bool soldierMode)
    {
        if (soldierMode) FinishLmbSoldiers(additive);
        else FinishLmbSquads(additive);
    }

    private void FinishLmbSquads(bool additive)
    {
        if (IsBoxSelecting)
        {
            var hits = FindPlayerSquadsInRect(SelectionRectWorld);
            if (additive)
            {
                SelectedSoldierIds.Clear();
                foreach (int sqId in hits) if (!SelectedSquadIds.Contains(sqId)) SelectedSquadIds.Add(sqId);
            }
            else SetSelectedSquads(hits);
        }
        else
        {
            var clickWorld = GetMouseWorldMeters();
            var hitGen = PickPlayerGeneralAt(clickWorld);
            if (hitGen != null && !additive)
            {
                bool alreadySoleGen = SelectedSquadIds.Count == 0
                    && SelectedSoldierIds.Count == 1
                    && SelectedSoldierIds[0] == hitGen.SoldierId;
                if (alreadySoleGen) SelectSingle(hitGen.SquadId);
                else SetSelectedSoldiers(new[] { hitGen.SoldierId });
                return;
            }
            int hitId = PickPlayerSquadAt(clickWorld);
            if (hitId != -1)
            {
                float nowSec = Time.GetTicksMsec() * 0.001f;
                bool isDoubleClick = !additive && hitId == _lastLmbSquadId && (nowSec - _lastLmbClickTime) <= 0.34f;
                _lastLmbClickTime = nowSec;
                _lastLmbSquadId = hitId;

                if (isDoubleClick)
                {
                    SelectAllSameUnitType(hitId);
                }
                else if (additive)
                {
                    SelectedSoldierIds.Clear();
                    SelectedFortressId = -1;
                    if (!SelectedSquadIds.Remove(hitId)) SelectedSquadIds.Add(hitId);
                }
                else SelectSingle(hitId);
            }
            else if (!additive)
            {
                var hitFort = World.Fortresses?.GetFortressAtPoint(clickWorld);
                if (hitFort != null && hitFort.OwnerFaction == 0) SelectFortress(hitFort.Id);
                else ClearSelection();
            }
        }
    }

    private void SelectAllSameUnitType(int seedSquadId)
    {
        var seedSq = World?.GetSquad(seedSquadId);
        if (seedSq == null || seedSq.IsBaggageTrain || seedSq.IsGrainConvoy) return;
        var matched = new List<int>();
        foreach (var sq in World.Squads)
        {
            if (sq.Faction != 0 || sq.IsDeserter || sq.IsCourier || sq.IsGrainConvoy || sq.IsBaggageTrain || World.GetSquadAliveCount(sq.Id) <= 0) continue;
            if (sq.UnitType == seedSq.UnitType) matched.Add(sq.Id);
        }
        if (matched.Count > 0)
        {
            SetSelectedSquads(matched);
            OrderSoundRequested?.Invoke("ui", seedSq.AnchorPos);
        }
    }

    private GeneralSystem.GeneralInstance PickPlayerGeneralAt(Vector2 worldPos)
    {
        if (World == null || World.Generals.Generals.Count == 0) return null;
        var k = World.Kernel;
        GeneralSystem.GeneralInstance best = null;
        float bestDistSq = 1.45f * 1.45f;
        foreach (var gen in World.Generals.Generals)
        {
            if (!gen.Alive || gen.Faction != 0) continue;
            int sid = gen.SoldierId;
            if ((uint)sid >= (uint)k.SoldierCount || k.AliveArr[sid] == 0) continue;
            float dx = k.PosXArr[sid] - worldPos.X;
            float dy = k.PosYArr[sid] - worldPos.Y;
            float dSq = dx * dx + dy * dy;
            if (dSq <= bestDistSq) { bestDistSq = dSq; best = gen; }
        }
        return best;
    }

    private void FinishLmbSoldiers(bool additive)
    {
        if (IsBoxSelecting)
        {
            var hits = FindPlayerSoldiersInRect(SelectionRectWorld);
            if (additive)
            {
                SelectedSquadIds.Clear();
                foreach (int sid in hits) if (!SelectedSoldierIds.Contains(sid)) SelectedSoldierIds.Add(sid);
            }
            else SetSelectedSoldiers(hits);
        }
        else
        {
            var clickWorld = GetMouseWorldMeters();
            int hitSid = PickPlayerSoldierAt(clickWorld);
            if (hitSid != -1)
            {
                if (additive)
                {
                    SelectedSquadIds.Clear();
                    SelectedFortressId = -1;
                    if (!SelectedSoldierIds.Remove(hitSid)) SelectedSoldierIds.Add(hitSid);
                }
                else SetSelectedSoldiers(new[] { hitSid });
            }
            else if (!additive)
            {
                var hitFort = World.Fortresses?.GetFortressAtPoint(clickWorld);
                if (hitFort != null && hitFort.OwnerFaction == 0) SelectFortress(hitFort.Id);
                else ClearSelection();
            }
        }
    }

    private int PickPlayerSquadAt(Vector2 worldPos, float radius = 4.5f)
    {
        int bestId = -1;
        float bestDistSq = radius * radius;
        var k = World.Kernel;
        foreach (var sq in World.Squads)
        {
            if (sq.Faction != 0 || sq.IsDeserter || sq.IsCourier || sq.IsGrainConvoy || World.GetSquadAliveCount(sq.Id) == 0) continue;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                float dSq = new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(worldPos);
                if (dSq < bestDistSq) { bestDistSq = dSq; bestId = sq.Id; }
            }
            float aSq = sq.AnchorPos.DistanceSquaredTo(worldPos);
            if (aSq < bestDistSq) { bestDistSq = aSq; bestId = sq.Id; }
        }
        return bestId;
    }

    private List<int> FindPlayerSquadsInRect(Rect2 rect)
    {
        var hits = new List<int>();
        var k = World.Kernel;
        foreach (var sq in World.Squads)
        {
            if (sq.Faction != 0 || sq.IsDeserter || sq.IsCourier || sq.IsGrainConvoy) continue;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] != 0 && rect.HasPoint(new Vector2(k.PosXArr[sid], k.PosYArr[sid])))
                { hits.Add(sq.Id); break; }
            }
        }
        return hits;
    }

    private int PickPlayerSoldierAt(Vector2 worldPos)
    {
        int bestSid = -1;
        float bestDistSq = 1.35f * 1.35f;
        var k = World.Kernel;
        int n = k.SoldierCount;
        for (int sid = 0; sid < n; sid++)
        {
            if (k.AliveArr[sid] == 0 || k.FactionArr[sid] != 0) continue;
            float dSq = new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(worldPos);
            if (dSq < bestDistSq) { bestDistSq = dSq; bestSid = sid; }
        }
        return bestSid;
    }

    private List<int> FindPlayerSoldiersInRect(Rect2 rect)
    {
        var hits = new List<int>();
        var k = World.Kernel;
        int n = k.SoldierCount;
        for (int sid = 0; sid < n; sid++)
            if (k.AliveArr[sid] != 0 && k.FactionArr[sid] == 0 && rect.HasPoint(new Vector2(k.PosXArr[sid], k.PosYArr[sid])))
                hits.Add(sid);
        return hits;
    }

    private void RebuildPreviewOrders()
    {
        _previewOrders.Clear();
        PruneInvalidSelections();
        if (SelectedSoldierIds.Count > 0) { RebuildSoldierDetachPreview(); return; }

        var activeIds = new List<int>();
        foreach (int sqId in SelectedSquadIds)
            if (World.GetSquad(sqId) != null && World.GetSquadAliveCount(sqId) > 0) activeIds.Add(sqId);
        if (activeIds.Count == 0) return;

        if (!_rmbIsFormationDrag)
        {
            var avgPos = Vector2.Zero;
            foreach (int sqId in activeIds)
            {
                var sqR = World.GetSquad(sqId);
                if (_rmbAppendMode && sqR.PathWaypoints.Length > sqR.PathIndex) avgPos += sqR.PathWaypoints[^1];
                else avgPos += World.GetSquadCentroid(sqId);
            }
            avgPos /= activeIds.Count;
            var toDest = _rmbStartWorld - avgPos;
            float rallyFacing = toDest.LengthSquared() > 0.01f ? toDest.Angle() : World.GetSquad(activeIds[0]).AnchorFacing;
            int enemyHit = PickGuideEnemy(_rmbStartWorld);
            bool siegeHit = enemyHit < 0 && IsEnemyWallAt(_rmbStartWorld);

            var item = new InternalPreviewOrder
            {
                SquadIds = activeIds,
                IsDetach = false,
                Append = _rmbAppendMode,
                Visual = new PreviewOrderItem
                {
                    Mode = "rally",
                    GuideOrigin = avgPos,
                    TargetPos = _rmbStartWorld,
                    TargetFacing = rallyFacing,
                    GuideEnemyId = enemyHit,
                    GuideSiege = siegeHit,
                },
            };
            if (enemyHit < 0 && !siegeHit)
            {
                var goalsR = RallyGoals(activeIds, item.Visual);
                var clickSlots = new List<Vector2>();
                bool anyValid = false;
                var adapted = new Dictionary<int, Vector2>();
                foreach (int sqId in activeIds)
                {
                    var sqC = World.GetSquad(sqId);
                    var gPos = goalsR.GetValueOrDefault(sqId, _rmbStartWorld);
                    var baseSlots = GetSquadPreviewSlots(sqC);
                    var prev = SquadSystem.ComputeDeployPreview(World, gPos, rallyFacing, baseSlots, sqC.Spacing, sqC.Cols, true);
                    if (prev.Valid)
                    {
                        anyValid = true;
                        adapted[sqId] = prev.Center;
                        clickSlots.AddRange(prev.WorldSlots);
                    }
                }
                item.Visual.PreviewValid = anyValid;
                item.Visual.WorldSlots = clickSlots.ToArray();
                item.AdaptedGoals = adapted;
            }
            _previewOrders.Add(item);
            return;
        }

        // Total War style Free Line-Width Drag: A (_rmbStartWorld) -> B (_rmbCurrentWorld)
        // Frontline span = |B - A|, center = (A+B)/2, facing = perpendicular oriented away from army origin.
        var avgOrigin = Vector2.Zero;
        foreach (int sqId in activeIds)
        {
            var sq = World.GetSquad(sqId);
            if (_rmbAppendMode && sq.PathWaypoints.Length > sq.PathIndex) avgOrigin += sq.PathWaypoints[^1];
            else avgOrigin += World.GetSquadCentroid(sqId);
        }
        avgOrigin /= activeIds.Count;

        var dragVec = _rmbCurrentWorld - _rmbStartWorld;
        float lineWidth = dragVec.Length();
        var lineCenter = (_rmbStartWorld + _rmbCurrentWorld) * 0.5f;
        Vector2 rightDir;
        Vector2 fwdDir;
        if (lineWidth >= 1.2f)
        {
            rightDir = dragVec / lineWidth;
            fwdDir = new Vector2(rightDir.Y, -rightDir.X);
            if (fwdDir.Dot(lineCenter - avgOrigin) < 0.0f)
            {
                fwdDir = -fwdDir;
                rightDir = -rightDir;
            }
        }
        else
        {
            var toDest = _rmbStartWorld - avgOrigin;
            float fallback = toDest.LengthSquared() > 0.01f ? toDest.Angle() : World.GetSquad(activeIds[0]).AnchorFacing;
            fwdDir = Vector2.FromAngle(fallback);
            rightDir = fwdDir.Orthogonal();
            lineCenter = _rmbStartWorld;
        }
        float facing = fwdDir.Angle();

        bool clampFinite = !World.IsInfiniteWorld && World.Terrain != null;
        var minB = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
        var maxB = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
        if (clampFinite)
        {
            minB = World.Terrain.Origin + new Vector2(5.0f, 5.0f);
            maxB = World.Terrain.Origin + new Vector2(
                (World.Terrain.Width - 1) * World.Terrain.CellSize - 5.0f,
                (World.Terrain.Height - 1) * World.Terrain.CellSize - 5.0f);
        }

        int totalAlive = 0;
        var alivePerSq = new int[activeIds.Count];
        for (int i = 0; i < activeIds.Count; i++)
        {
            alivePerSq[i] = Math.Max(1, World.GetSquadAliveCount(activeIds[i]));
            totalAlive += alivePerSq[i];
        }

        float usableSpan = MathF.Max(lineWidth, activeIds.Count * 4.0f);
        float gapTotal = MathF.Max(0, activeIds.Count - 1) * MultiSquadGapM;
        float netSpan = MathF.Max(activeIds.Count * 2.5f, usableSpan - gapTotal);
        float cursorLat = -(netSpan + gapTotal) * 0.5f;

        for (int i = 0; i < activeIds.Count; i++)
        {
            int sqId = activeIds[i];
            var sqObj = World.GetSquad(sqId);
            float share = (float)alivePerSq[i] / Math.Max(1, totalAlive);
            float segW = MathF.Max(2.5f, netSpan * share);
            int forcedCols = FormationPresets.ComputeColsForLineWidth(alivePerSq[i], sqObj.Spacing, segW);
            var resizedSlots = GetSquadPreviewSlotsWithCols(sqObj, forcedCols);
            float actualW = EstimateFrontageFromSlots(resizedSlots);
            float latCenter = cursorLat + segW * 0.5f;
            cursorLat += segW + MultiSquadGapM;

            var pos = lineCenter + rightDir * latCenter;
            if (clampFinite) pos = new Vector2(Math.Clamp(pos.X, minB.X, maxB.X), Math.Clamp(pos.Y, minB.Y, maxB.Y));
            var prevD = SquadSystem.ComputeDeployPreview(World, pos, facing, resizedSlots, sqObj.Spacing, forcedCols, false);
            _previewOrders.Add(new InternalPreviewOrder
            {
                SquadId = sqId,
                Append = _rmbAppendMode,
                ForcedCols = forcedCols,
                Visual = new PreviewOrderItem
                {
                    Mode = "squad",
                    GuideOrigin = World.GetSquadCentroid(sqId),
                    TargetPos = prevD.Valid ? prevD.Center : pos,
                    TargetFacing = facing,
                    LocalSlots = resizedSlots,
                    WorldSlots = prevD.WorldSlots,
                    PreviewValid = prevD.Valid,
                    DragLineStart = i == 0 ? _rmbStartWorld : Vector2.Inf,
                    DragLineEnd = i == 0 ? _rmbCurrentWorld : Vector2.Inf,
                },
            });
        }
    }

    private void RebuildSoldierDetachPreview()
    {
        var k = World.Kernel;
        var avgPos = Vector2.Zero;
        float spacingSum = 0.0f;
        int spacingCount = 0;
        var seenSq = new HashSet<int>();

        foreach (int sid in SelectedSoldierIds)
        {
            avgPos += new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
            int sqId = k.WorldSquadIdArr[sid];
            if (seenSq.Add(sqId))
            {
                var sq = World.GetSquad(sqId);
                if (sq != null) { spacingSum += sq.Spacing; spacingCount++; }
            }
        }
        avgPos /= SelectedSoldierIds.Count;
        float spacing = spacingCount > 0 ? spacingSum / spacingCount : 1.6f;

        if (!_rmbIsFormationDrag)
        {
            var toDest = _rmbStartWorld - avgPos;
            float rf = toDest.LengthSquared() > 0.01f ? toDest.Angle() : k.FacingArr[SelectedSoldierIds[0]];
            _previewOrders.Add(new InternalPreviewOrder
            {
                IsDetach = true,
                SoldierIds = new List<int>(SelectedSoldierIds),
                Visual = new PreviewOrderItem
                {
                    Mode = "rally",
                    GuideOrigin = avgPos,
                    GuideEnemyId = PickGuideEnemy(_rmbStartWorld),
                    TargetPos = _rmbStartWorld,
                    TargetFacing = rf,
                },
            });
            return;
        }

        var dragVec = _rmbCurrentWorld - _rmbStartWorld;
        float facing = dragVec.Length() >= 1.0f ? dragVec.Angle()
            : ((_rmbStartWorld - avgPos).LengthSquared() > 0.01f ? (_rmbStartWorld - avgPos).Angle() : k.FacingArr[SelectedSoldierIds[0]]);
        var slots = SquadSystem.PreviewSlotsForSoldiers(World, SelectedSoldierIds, spacing).ToArray();
        var prevDet = SquadSystem.ComputeDeployPreview(World, _rmbStartWorld, facing, slots, spacing, SquadSystem.RecommendedCols(slots.Length), false);
        _previewOrders.Add(new InternalPreviewOrder
        {
            IsDetach = true,
            SoldierIds = new List<int>(SelectedSoldierIds),
            Visual = new PreviewOrderItem
            {
                Mode = "detach",
                GuideOrigin = avgPos,
                TargetPos = prevDet.Valid ? prevDet.Center : _rmbStartWorld,
                TargetFacing = facing,
                LocalSlots = slots,
                WorldSlots = prevDet.WorldSlots,
                PreviewValid = prevDet.Valid,
            },
        });
    }

    private void IssueClick(Squad sq, InternalPreviewOrder item, Vector2 goal)
    {
        if (sq == null) return;
        int enemy = item.Visual.GuideEnemyId;
        bool append = item.Append;
        float now = Time.GetTicksMsec() * 0.001f;
        var clickPt = item.Visual.TargetPos;

        if (!append && now - sq.LastGroundClick <= 0.42f)
            sq.GroundClickStreak = Math.Min(3, sq.GroundClickStreak + 1);
        else
            sq.GroundClickStreak = append ? 0 : 1;
        sq.LastGroundClick = append ? -1000.0f : now;

        bool forceMove = !append && sq.GroundClickStreak >= 2;
        bool sprint = !append && sq.GroundClickStreak >= 3;

        if (enemy >= 0)
        {
            FieldOrders.Attack(World, sq, enemy, append, false, clickPt, default, false, forceMove, sprint);
            World.StampAttackPulse(clickPt, false);
            OrderSoundRequested?.Invoke(sprint ? "sprint" : (forceMove ? "force_march" : "attack"), clickPt);
        }
        else
        {
            bool isSiegeClick = IsEnemyWallAt(goal);
            bool keepForm = _rmbHoldFormationMode && !isSiegeClick;
            float moveFacing = keepForm ? sq.AnchorFacing : item.Visual.TargetFacing;
            World.IssueSquadMoveOrder(sq.Id, goal, moveFacing, forceMarch: forceMove, append: append,
                rallyMode: false, preservePending: false, forceFormation: keepForm, preserveStandingOrder: false,
                sprint: sprint, fromDeferred: false, keepFormationMarch: keepForm);
            if (isSiegeClick || sq.SiegeTargetWallId != -1)
            {
                World.StampAttackPulse(clickPt, true);
                OrderSoundRequested?.Invoke(sprint ? "sprint" : "attack", clickPt);
            }
            else
            {
                OrderSoundRequested?.Invoke(sprint ? "sprint" : (forceMove ? "force_march" : "move"), goal);
            }
        }
        StampGuide(sq.Id, sq.AttackId);
    }

    private bool IsEnemyWallAt(Vector2 pos)
    {
        if (World?.Fortresses == null || World.Fortresses.IsEmpty()) return false;
        var seg = World.Fortresses.GetWallAtPoint(pos, 0.6f);
        return seg != null && !seg.IsBreached && !seg.IsGateOpen && seg.Faction != 0;
    }

    private Dictionary<int, Vector2> RallyGoals(IReadOnlyList<int> ids, PreviewOrderItem item)
    {
        var goals = new Dictionary<int, Vector2>();
        var p = item.TargetPos;
        if (ids.Count < 2 || item.GuideEnemyId >= 0 || World.Fortresses.GetWallAtPoint(p, 0.4f) != null)
            return goals;
        var side = Vector2.FromAngle(item.TargetFacing).Orthogonal();
        var ordered = new List<int>(ids);
        ordered.Sort((a, b) => side.Dot(World.GetSquad(a).AnchorPos).CompareTo(side.Dot(World.GetSquad(b).AnchorPos)));
        float span = 0.0f;
        var offsets = new Dictionary<int, float>(ordered.Count);
        foreach (int id in ordered)
        {
            float width = MathF.Max(6.0f, MathF.Sqrt(World.GetSquadAliveCount(id)) * 1.6f + 2.0f);
            offsets[id] = span + width * 0.5f;
            span += width;
        }
        foreach (int id in ordered)
        {
            var cand = p + side * (offsets[id] - span * 0.5f);
            goals[id] = World.IsPointTraversable(cand, 0) ? cand : p;
        }
        return goals;
    }

    private void CommitPreviewOrders()
    {
        var orderedItems = new List<InternalPreviewOrder>(_previewOrders);
        if (orderedItems.Count > 1 && World.NavGrid != null)
        {
            var winC = World.NavGrid.WindowCenter;
            orderedItems.Sort((a, b) =>
            {
                var sqA = World.GetSquad(a.SquadId);
                var sqB = World.GetSquad(b.SquadId);
                float da = sqA != null ? sqA.AnchorPos.DistanceSquaredTo(winC) : 0.0f;
                float db = sqB != null ? sqB.AnchorPos.DistanceSquaredTo(winC) : 0.0f;
                return da.CompareTo(db);
            });
        }
        foreach (var item in orderedItems)
        {
            string mode = item.Visual.Mode;
            if (mode == "rally")
            {
                if (item.IsDetach)
                {
                    int newSqR = World.DetachSoldiersToNewSquad(item.SoldierIds, item.Visual.TargetPos, item.Visual.TargetFacing, false, true);
                    if (newSqR != -1) { SelectSingle(newSqR); IssueClick(World.GetSquad(newSqR), item, item.Visual.TargetPos); }
                }
                else
                {
                    var sqIdsR = new List<int>(item.SquadIds);
                    if (sqIdsR.Count > 1 && World.NavGrid != null)
                    {
                        var winCr = World.NavGrid.WindowCenter;
                        sqIdsR.Sort((a, b) =>
                        {
                            var sqA = World.GetSquad(a); var sqB = World.GetSquad(b);
                            float da = sqA != null ? sqA.AnchorPos.DistanceSquaredTo(winCr) : 0.0f;
                            float db = sqB != null ? sqB.AnchorPos.DistanceSquaredTo(winCr) : 0.0f;
                            return da.CompareTo(db);
                        });
                    }
                    var goals = RallyGoals(sqIdsR, item.Visual);
                    foreach (int sqIdR in sqIdsR)
                    {
                        var goalR = item.AdaptedGoals != null && item.AdaptedGoals.TryGetValue(sqIdR, out var ag)
                            ? ag : goals.GetValueOrDefault(sqIdR, item.Visual.TargetPos);
                        IssueClick(World.GetSquad(sqIdR), item, goalR);
                    }
                }
            }
            else if (mode == "detach")
            {
                int newSqId = World.DetachSoldiersToNewSquad(item.SoldierIds, item.Visual.TargetPos, item.Visual.TargetFacing, true, false);
                if (newSqId != -1) { SelectSingle(newSqId); StampGuide(newSqId); }
            }
            else
            {
                var dragSq = World.GetSquad(item.SquadId);
                if (dragSq != null)
                {
                    dragSq.GroundClickStreak = 0;
                    dragSq.LastGroundClick = -1000.0f;
                    if (item.ForcedCols > 0)
                        FormationPresets.ApplyCols(World, dragSq, item.ForcedCols);
                }
                World.IssueSquadMoveOrder(item.SquadId, item.Visual.TargetPos, item.Visual.TargetFacing,
                    forceMarch: false, append: item.Append, rallyMode: false, preservePending: false, forceFormation: true,
                    preserveStandingOrder: false, sprint: false, fromDeferred: false, keepFormationMarch: _rmbHoldFormationMode);
                StampGuide(item.SquadId);
            }
        }
    }

    private void StampGuide(int squadId, int enemyId = -1)
    {
        var sq = World.GetSquad(squadId);
        if (sq == null) return;
        sq.GuideIssuedAt = Time.GetTicksMsec() * 0.001f;
        sq.GuideEnemyId = enemyId;
        World.StampVisualOrder(sq);
    }

    public int PickOwnDeserterSquadAt(Vector2 pos, float radiusM = 3.2f)
    {
        if (World == null) return -1;
        float nearest = radiusM * radiusM;
        int found = -1;
        var k = World.Kernel;
        foreach (var sq in World.Squads)
        {
            if (!sq.IsDeserter || sq.OriginFaction != FactionDefs.Player) continue;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                float d = new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(pos);
                if (d < nearest) { nearest = d; found = sq.Id; }
            }
        }
        return found;
    }

    public int PickNonPlayerSquadAt(Vector2 pos, float radiusM = 2.6f)
    {
        float nearest = radiusM * radiusM;
        int found = -1;
        var k = World.Kernel;
        int n = k.SoldierCount;
        for (int sid = 0; sid < n; sid++)
        {
            if (k.AliveArr[sid] == 0 || k.FactionArr[sid] == 0 || k.WorldSquadIdArr[sid] < 0) continue;
            if (World.FogOfWarEnabled && !World.Diplomacy.IsAllied(0, k.FactionArr[sid]) && k.VisibilityTierArr[sid] < VisionDefs.Obscured) continue;
            float d = new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(pos);
            if (d < nearest) { nearest = d; found = k.WorldSquadIdArr[sid]; }
        }
        return found;
    }

    private int PickGuideEnemy(Vector2 pos)
    {
        float nearest = 2.5f * 2.5f;
        int found = -1;
        var k = World.Kernel;
        int n = k.SoldierCount;
        for (int sid = 0; sid < n; sid++)
        {
            if (k.AliveArr[sid] == 0 || k.FactionArr[sid] == 0 || k.WorldSquadIdArr[sid] < 0) continue;
            if (!World.Diplomacy.IsHostile(FactionDefs.Player, k.FactionArr[sid])) continue;
            if (World.FogOfWarEnabled && k.VisibilityTierArr[sid] < VisionDefs.Obscured) continue;
            float d = new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(pos);
            if (d < nearest) { nearest = d; found = k.WorldSquadIdArr[sid]; }
        }
        return found;
    }

    private Vector2[] GetSquadPreviewSlots(Squad sq)
    {
        if (sq == null) return Array.Empty<Vector2>();
        var k = World.Kernel;
        var livingIds = new List<int>(sq.SoldierIds.Count);
        foreach (int sid in sq.SoldierIds) if (k.AliveArr[sid] != 0) livingIds.Add(sid);
        if (livingIds.Count == sq.SoldierIds.Count) return sq.FormationSlots.ToArray();
        return SquadSystem.PreviewSlotsForSoldiers(World, livingIds, sq.Spacing).ToArray();
    }

    private Vector2[] GetSquadPreviewSlotsWithCols(Squad sq, int cols)
    {
        if (sq == null) return Array.Empty<Vector2>();
        var k = World.Kernel;
        int melee = 0, ranged = 0;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            if (k.IsUnitRanged(k.UnitTypeIdArr[sid])) ranged++; else melee++;
        }
        if (melee + ranged <= 0) return Array.Empty<Vector2>();
        return SquadSystem.GenerateMixedGridSlots(melee, ranged, Math.Clamp(cols, 1, melee + ranged), sq.Spacing, sq.Spacing).AllSlots.ToArray();
    }

    private static float EstimateFrontageFromSlots(Vector2[] slots)
    {
        if (slots == null || slots.Length == 0) return 6.0f;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        foreach (var off in slots) { if (off.Y < minY) minY = off.Y; if (off.Y > maxY) maxY = off.Y; }
        return MathF.Max(4.0f, (maxY - minY) + 1.2f);
    }

    private static Rect2 MakeRect(Vector2 a, Vector2 b) =>
        new(new Vector2(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y)), new Vector2(MathF.Abs(b.X - a.X), MathF.Abs(b.Y - a.Y)));
}
