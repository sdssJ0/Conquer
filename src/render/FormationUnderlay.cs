using System;
using System.Collections.Generic;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Formation shadow and individual soldier selection corner frame underlay (z_index = 28).
/// Ported from src/render/formation_underlay.gd.
/// </summary>
public partial class FormationUnderlay : Node2D
{
    private const float Px = RenderConstants.PixelsPerMeter;
    private readonly FormationShadows _shadows = new();
    private BattleWorld _world;
    private int _tick = -1;
    private readonly List<int> _selection = new();
    private readonly List<int> _soldierSelection = new();
    private Rect2 _area;
    private long _revision = -1;
    private bool _fog;
    private readonly List<Rect2> _soldierFrames = new();

    public FormationUnderlay()
    {
        ZIndex = 28;
    }

    public void Sync(BattleWorld world, IReadOnlyList<int> selectedSquadIds, IReadOnlyList<int> selectedSoldierIds, Rect2 rect)
    {
        int tick = world != null ? world.TickCount : -1;
        long revision = world != null ? world.Kernel.ViewVersion : -1;
        bool fog = world != null && world.FogOfWarEnabled;
        if (revision == _revision && fog == _fog && world == _world && tick == _tick
            && ListsEqual(_selection, selectedSquadIds) && ListsEqual(_soldierSelection, selectedSoldierIds)
            && _area.Encloses(rect))
            return;

        _revision = revision;
        _fog = fog;
        _world = world;
        _tick = tick;
        CopyList(_selection, selectedSquadIds);
        CopyList(_soldierSelection, selectedSoldierIds);
        _area = rect.Grow(12.0f);

        bool wasVisible = _soldierFrames.Count > 0;
        _soldierFrames.Clear();

        if (world != null)
        {
            var k = world.Kernel;
            int n = k.SoldierCount;
            if (selectedSoldierIds != null)
            {
                for (int i = 0; i < selectedSoldierIds.Count; i++)
                {
                    int sid = selectedSoldierIds[i];
                    if ((uint)sid >= (uint)n) continue;
                    if (k.AliveArr[sid] != 0 && k.FactionArr[sid] == 0)
                    {
                        var pos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                        if (_area.HasPoint(pos))
                            _soldierFrames.Add(new Rect2(pos * Px, Vector2.Zero).Grow(Px * 0.85f));
                    }
                }
            }

            var selectedSet = selectedSquadIds != null && selectedSquadIds.Count > 0 ? new HashSet<int>(selectedSquadIds) : null;
            var spacing = new float[world.Squads.Count];
            for (int i = 0; i < world.Squads.Count; i++)
            {
                var sq = world.Squads[i];
                bool selected = selectedSet != null && selectedSet.Contains(sq.Id);
                if (!sq.SimActive || (!selected && (sq.RallyMarch || !_area.HasPoint(sq.AnchorPos))))
                    spacing[i] = -1.0f;
                else
                    spacing[i] = selected ? 0.0f : MathF.Max(0.001f, sq.Spacing);
            }
            wasVisible = _shadows.Prepare(k, spacing, Px, fog) || wasVisible;
        }

        if (world == null || wasVisible || _soldierFrames.Count > 0)
            QueueRedraw();
    }

    public override void _Draw()
    {
        if (_world != null) _shadows.DrawShadows(this, Px);
        for (int i = 0; i < _soldierFrames.Count; i++)
            _shadows.DrawCorners(this, _soldierFrames[i], Px);
    }

    private static bool ListsEqual(List<int> a, IReadOnlyList<int> b)
    {
        int bCount = b?.Count ?? 0;
        if (a.Count != bCount) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static void CopyList(List<int> dst, IReadOnlyList<int> src)
    {
        dst.Clear();
        if (src == null) return;
        for (int i = 0; i < src.Count; i++) dst.Add(src[i]);
    }
}
