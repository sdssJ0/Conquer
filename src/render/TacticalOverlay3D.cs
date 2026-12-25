using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Conquerer.Ui;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Screen-projected 2.5D tactical cue layer (CanvasLayer below HUD, active only in 2.5D mode):
/// Mirrors the essential 2D tactical feedback lost when BattlefieldView is hidden in 2.5D:
///   - CS-style Fog-of-War unseen enemy bearing crescents (red hostile / silver-white neutral)
///   - General star badges (including Player Avatar), squad status pills (Rest/Sleep/Shaken/Rout/Starving/Deserter/Provost)
///   - Baggage train &amp; grain convoy labels/bars, fortress capture progress &amp; starvation warnings
///   - Discipline execution/rally pulses &amp; secret collusion coin-exchange indicators
/// </summary>
public partial class TacticalOverlay3D : CanvasLayer
{
    private readonly OverlayCanvas _canvas;

    public TacticalOverlay3D()
    {
        Name = "TacticalOverlay3D";
        Layer = 4;
        _canvas = new OverlayCanvas
        {
            Name = "Canvas",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorsPreset = (int)Control.LayoutPreset.FullRect,
        };
        _canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_canvas);
    }

    public void SetActive(bool active)
    {
        Visible = active;
        _canvas.Visible = active;
    }

    public void Sync(BattleWorld world, CameraController3D cam3d, InteractionState selection, float simTime)
    {
        if (!Visible || world == null || cam3d?.Camera == null) return;
        _canvas.SyncState(world, cam3d, selection, simTime);
    }

    private sealed partial class OverlayCanvas : Control
    {
        private BattleWorld _world;
        private CameraController3D _cam3d;
        private InteractionState _selection;
        private float _simTime;
        private readonly HashSet<int> _selSet = new();

        public void SyncState(BattleWorld world, CameraController3D cam3d, InteractionState selection, float simTime)
        {
            _world = world;
            _cam3d = cam3d;
            _selection = selection;
            _simTime = simTime;
            QueueRedraw();
        }

        private Vector3 WorldTo3D(Vector2 worldM, float yLift)
        {
            float h = _world.Terrain != null ? _world.Terrain.GetHeight(worldM) : 0.0f;
            if (_world.Terrain != null && _world.Terrain.TryGetBridgeDeckHeight(worldM, out float by))
                h = MathF.Max(h, by);
            if (_world.Fortresses != null && !_world.Fortresses.IsEmpty())
                h = MathF.Max(h, _world.Fortresses.GetEffectiveHeight(worldM, h));
            return new Vector3(worldM.X, h + yLift, worldM.Y);
        }

        private bool TryProject(Vector2 worldM, float yLift, out Vector2 screenPos)
        {
            var cam = _cam3d.Camera;
            var p3 = WorldTo3D(worldM, yLift);
            if (cam.IsPositionBehind(p3))
            {
                screenPos = Vector2.Zero;
                return false;
            }
            screenPos = cam.UnprojectPosition(p3);
            var sz = GetViewportRect().Size;
            return screenPos.X >= -96.0f && screenPos.X <= sz.X + 96.0f
                && screenPos.Y >= -96.0f && screenPos.Y <= sz.Y + 96.0f;
        }

        // Projects a 3D world segment cleanly to 2D screen space WITHOUT dropping offscreen endpoints!
        // Clips against the camera near plane in 3D, then Cohen-Sutherland / Liang-Barsky clips in 2D
        // so far-distance command guide lines always draw smoothly all the way across the viewport edge!
        private bool TryProjectSegment3D(Vector3 a3, Vector3 b3, out Vector2 sa, out Vector2 sb)
        {
            var cam = _cam3d.Camera;
            var invCam = cam.GlobalTransform.AffineInverse();
            var va = invCam * a3;
            var vb = invCam * b3;
            const float nearZ = -2.2f; // Camera looks along -Z in Godot view space
            bool aIn = va.Z <= nearZ;
            bool bIn = vb.Z <= nearZ;
            if (!aIn && !bIn)
            {
                sa = sb = Vector2.Zero;
                return false;
            }
            if (!aIn)
            {
                float t = (nearZ - va.Z) / (vb.Z - va.Z);
                a3 = a3.Lerp(b3, t);
            }
            else if (!bIn)
            {
                float t = (nearZ - vb.Z) / (va.Z - vb.Z);
                b3 = b3.Lerp(a3, t);
            }
            sa = cam.UnprojectPosition(a3);
            sb = cam.UnprojectPosition(b3);
            return true;
        }

        private static bool ClipScreenSegment(Vector2 a, Vector2 b, Rect2 bounds, out Vector2 ca, out Vector2 cb)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float t0 = 0.0f, t1 = 1.0f;
            static bool ClipTest(float p, float q, ref float lo, ref float hi)
            {
                if (MathF.Abs(p) < 1e-6f) return q >= 0.0f;
                float r = q / p;
                if (p < 0.0f) { if (r > hi) return false; if (r > lo) lo = r; }
                else { if (r < lo) return false; if (r < hi) hi = r; }
                return true;
            }
            if (!ClipTest(-dx, a.X - bounds.Position.X, ref t0, ref t1)
                || !ClipTest(dx, bounds.End.X - a.X, ref t0, ref t1)
                || !ClipTest(-dy, a.Y - bounds.Position.Y, ref t0, ref t1)
                || !ClipTest(dy, bounds.End.Y - a.Y, ref t0, ref t1))
            {
                ca = cb = Vector2.Zero;
                return false;
            }
            ca = a + new Vector2(dx, dy) * t0;
            cb = a + new Vector2(dx, dy) * t1;
            return true;
        }

        public override void _Draw()
        {
            if (_world == null || _cam3d?.Camera == null) return;
            var font = ThemeDB.FallbackFont;
            float distScale = Math.Clamp(96.0f / MathF.Max(34.0f, _cam3d.DistanceM), 0.55f, 1.45f);

            _selSet.Clear();
            if (_selection?.SelectedSquadIds != null)
            {
                for (int i = 0; i < _selection.SelectedSquadIds.Count; i++)
                    _selSet.Add(_selection.SelectedSquadIds[i]);
            }

            DrawCommandGuidesAndBox(distScale);
            DrawBearingCrescents(distScale);
            DrawSquadAndGeneralBadges(font, distScale);
            DrawFortressCues(font, distScale);
            DrawWorldEventAndDisciplineCues(font, distScale);
        }

        private void DrawDashedPathProjected(IReadOnlyList<Vector2> worldPts, Color coreCol, float dashPx, float periodPx, float widthPx, float motionPx)
        {
            if (worldPts == null || worldPts.Count < 2) return;
            var outlineCol = new Color(0.11f, 0.08f, 0.06f, coreCol.A * 0.85f);
            float offset = Mathf.PosMod(-motionPx, periodPx);
            var vpRect = GetViewportRect().Grow(48.0f);

            // Subdivide long spans onto terrain and clip cleanly in 3D+2D so far offscreen destinations NEVER disappear!
            var poly3 = new List<Vector3>(worldPts.Count * 4);
            for (int i = 0; i < worldPts.Count; i++)
            {
                if (i > 0)
                {
                    var a = worldPts[i - 1];
                    var b = worldPts[i];
                    float d = a.DistanceTo(b);
                    int subs = Math.Clamp((int)(d / 8.0f), 1, 24);
                    for (int s = 1; s < subs; s++)
                        poly3.Add(WorldTo3D(a.Lerp(b, (float)s / subs), 0.28f));
                }
                poly3.Add(WorldTo3D(worldPts[i], 0.28f));
            }
            if (poly3.Count < 2) return;

            var segs = new List<Vector2>(poly3.Count * 8);
            for (int i = 1; i < poly3.Count; i++)
            {
                if (!TryProjectSegment3D(poly3[i - 1], poly3[i], out var sA, out var sB)) continue;
                float fullLen = sA.DistanceTo(sB);
                if (fullLen <= 0.5f) continue;

                if (ClipScreenSegment(sA, sB, vpRect, out var cA, out var cB))
                {
                    var delta = cB - cA;
                    float len = delta.Length();
                    if (len > 0.5f)
                    {
                        var dir = delta / len;
                        float clipStart = sA.DistanceTo(cA);
                        float localOff = Mathf.PosMod(offset + clipStart, periodPx);
                        float along = -localOff;
                        while (along < len)
                        {
                            float s0 = MathF.Max(0.0f, along);
                            float s1 = MathF.Min(len, along + dashPx);
                            if (s1 > s0 + 0.4f)
                            {
                                segs.Add(cA + dir * s0);
                                segs.Add(cA + dir * s1);
                            }
                            along += periodPx;
                        }
                    }
                }
                offset = Mathf.PosMod(offset + MathF.Min(fullLen, 4000.0f), periodPx);
            }
            if (segs.Count >= 2)
            {
                var arr = segs.ToArray();
                DrawMultiline(arr, outlineCol, widthPx + 2.2f, true);
                DrawMultiline(arr, coreCol, widthPx, true);
            }
        }

        private void DrawChevronScreen(Vector2 tip, Vector2 dir, Color col, float sizePx, float widthPx)
        {
            var pts = new[]
            {
                tip - dir.Rotated(0.56f) * sizePx,
                tip,
                tip - dir.Rotated(-0.56f) * sizePx,
            };
            DrawPolyline(pts, new Color(0.10f, 0.08f, 0.06f, col.A * 0.85f), widthPx + 2.2f, true);
            DrawPolyline(pts, col, widthPx, true);
        }

        private void DrawTargetMarkerProjected(Vector2 worldPos, float facing, Color col, bool attack, bool showFacing, float distScale)
        {
            if (!TryProject(worldPos, 0.28f, out var p)) return;
            float pulse = 0.92f + 0.08f * MathF.Sin(_simTime * 5.2f);
            float r = Math.Clamp(9.5f * distScale * pulse, 6.5f, 15.0f);
            float w = Math.Clamp(2.2f * distScale, 1.8f, 3.0f);
            var dark = new Color(0.10f, 0.08f, 0.06f, col.A * 0.85f);

            if (attack)
            {
                var h1 = new Vector2(r * 0.72f, r * 0.72f);
                var h2 = new Vector2(r * 0.72f, -r * 0.72f);
                DrawLine(p - h1, p + h1, dark, w + 2.2f, true);
                DrawLine(p - h2, p + h2, dark, w + 2.2f, true);
                DrawLine(p - h1, p + h1, col, w, true);
                DrawLine(p - h2, p + h2, col, w, true);
            }
            else
            {
                DrawArc(p, r, 0.0f, Mathf.Tau, 24, dark, w + 2.2f, true);
                DrawArc(p, r, 0.0f, Mathf.Tau, 24, col, w, true);
            }

            if (showFacing || attack)
            {
                var fwdWorld = worldPos + Vector2.FromAngle(facing) * 3.8f;
                if (TryProject(fwdWorld, 0.28f, out var fp))
                {
                    var sDir = fp - p;
                    if (sDir.LengthSquared() > 2.0f)
                    {
                        var u = sDir.Normalized();
                        DrawChevronScreen(p + u * (r + 9.0f * Math.Clamp(distScale, 0.8f, 1.25f)), u, col, 7.5f * Math.Clamp(distScale, 0.8f, 1.25f), w);
                    }
                }
            }
        }

        private void DrawCommandGuidesAndBox(float distScale)
        {
            if (_selection == null) return;
            float dash = Math.Clamp(9.5f * distScale, 6.5f, 13.0f);
            float period = dash * 1.72f;
            float lineW = Math.Clamp(2.2f * distScale, 1.8f, 3.0f);
            float motion = _simTime * 26.0f;

            // 1. Crisp 2D-style LMB Box-Selection Frame
            if (_selection.IsBoxSelecting && _selection.SelectionRectWorld.Size.LengthSquared() > 0.05f)
            {
                var r = _selection.SelectionRectWorld;
                var corners = new[]
                {
                    r.Position,
                    new Vector2(r.End.X, r.Position.Y),
                    r.End,
                    new Vector2(r.Position.X, r.End.Y),
                };
                var scr = new Vector2[4];
                bool allOk = true;
                for (int i = 0; i < 4; i++)
                    if (!TryProject(corners[i], 0.30f, out scr[i])) { allOk = false; break; }
                if (allOk)
                {
                    var boxCol = _selection.IsSoldierBox ? new Color("#64DEFF", 0.95f) : new Color("#F6DF78", 0.95f);
                    DrawColoredPolygon(scr, new Color(boxCol.R, boxCol.G, boxCol.B, 0.14f));
                    var loop = new[] { scr[0], scr[1], scr[2], scr[3], scr[0] };
                    DrawPolyline(loop, new Color(0.08f, 0.06f, 0.05f, 0.78f), 4.0f, true);
                    DrawPolyline(loop, boxCol, 2.0f, true);
                }
            }

            bool hasPreview = _selection.PreviewOrders != null && _selection.PreviewOrders.Count > 0;

            // 2. Persistent Shrinking Multi-Waypoint Dashed Guides for Selected Squads (matches 2D CommandGuideRenderer!)
            if (!hasPreview && _selection.SelectedSquadIds != null)
            {
                var pts = new List<Vector2>(16);
                for (int i = 0; i < _selection.SelectedSquadIds.Count; i++)
                {
                    var sq = _world.GetSquad(_selection.SelectedSquadIds[i]);
                    if (sq == null || !sq.SimActive || sq.Faction != FactionDefs.Player) continue;
                    if (_world.GetSquadAliveCount(sq.Id) <= 0) continue;

                    var origin = _world.GetSquadCentroid(sq.Id);
                    pts.Clear();
                    pts.Add(origin);

                    bool isAttack = false;
                    Color gCol = sq.Sprint
                        ? new Color("#F25E33", 0.95f)
                        : (sq.ForceMarch ? new Color("#E69C38", 0.94f) : new Color("#EAD082", 0.92f));
                    float endFacing = sq.FinalFacing;

                    if (sq.AttackId >= 0)
                    {
                        var tgt = _world.GetSquad(sq.AttackId);
                        if (tgt != null && tgt.SimActive)
                        {
                            pts.Add(_world.GetSquadCentroid(tgt.Id));
                            isAttack = true;
                            gCol = new Color("#E84538", 0.95f);
                            endFacing = (pts[pts.Count - 1] - origin).Angle();
                        }
                    }
                    else if (sq.SiegeTargetWallId >= 0 && _world.Fortresses != null && sq.SiegeTargetWallId < _world.Fortresses.WallSegments.Count)
                    {
                        pts.Add(_world.Fortresses.WallSegments[sq.SiegeTargetWallId].Center);
                        isAttack = true;
                        gCol = new Color("#EC642C", 0.95f);
                        endFacing = (pts[pts.Count - 1] - origin).Angle();
                    }
                    else
                    {
                        if (sq.PathWaypoints != null && sq.PathWaypoints.Length > 0 && sq.PathIndex < sq.PathWaypoints.Length)
                        {
                            // Follow exact remaining NavGrid waypoints (around cliffs, over bridges & fords!)
                            for (int wi = sq.PathIndex; wi < sq.PathWaypoints.Length; wi++)
                            {
                                if (pts[pts.Count - 1].DistanceSquaredTo(sq.PathWaypoints[wi]) > 0.36f)
                                    pts.Add(sq.PathWaypoints[wi]);
                            }
                        }
                        // Always extend to true far destination (sq.LongGoal in InfiniteWorld or sq.TargetPos)!
                        Vector2 finalGoal = (sq.HasLongGoal && sq.LongGoalPos.IsFinite()) ? sq.LongGoalPos : sq.TargetPos;
                        bool hasMoveIntent = sq.HasLongGoal || sq.OrderKind == OrderKind.Move || sq.OrderKind == OrderKind.Patrol
                            || (sq.PathWaypoints != null && sq.PathIndex < sq.PathWaypoints.Length);
                        if (hasMoveIntent && finalGoal.IsFinite() && pts[pts.Count - 1].DistanceSquaredTo(finalGoal) > 2.2f * 2.2f)
                            pts.Add(finalGoal);
                    }

                    if (pts.Count >= 2 && origin.DistanceSquaredTo(pts[pts.Count - 1]) > 2.0f * 2.0f)
                    {
                        DrawDashedPathProjected(pts, gCol, dash, period, lineW, motion);
                        DrawTargetMarkerProjected(pts[pts.Count - 1], endFacing, gCol, isAttack, true, distScale);
                    }
                }
            }

            // 3. Active RMB Drag Preview Dashed Guides & Target Markers (paired with 3D ground formation ghosts)
            if (hasPreview)
            {
                foreach (var item in _selection.PreviewOrders)
                {
                    bool isAtk = item.GuideEnemyId >= 0 || item.GuideSiege;
                    var col = !item.PreviewValid
                        ? new Color("#F04438", 0.96f)
                        : (isAtk ? new Color("#EA4235", 0.96f)
                            : (item.Mode == "detach" ? new Color("#5CD8FF", 0.96f) : new Color("#F2DA7A", 0.96f)));

                    if (float.IsFinite(item.GuideOrigin.X) && item.GuideOrigin.DistanceSquaredTo(item.TargetPos) > 1.2f)
                    {
                        DrawDashedPathProjected(new[] { item.GuideOrigin, item.TargetPos }, col, dash, period, lineW, motion * 1.25f);
                    }
                    DrawTargetMarkerProjected(item.TargetPos, item.TargetFacing, col, isAtk, item.PreviewValid, distScale);
                }
            }
        }

        private void DrawBearingCrescents(float distScale)
        {
            if (!_world.FogOfWarEnabled || _world.VisionSystem == null) return;
            var hints = _world.VisionSystem.BearingIndicators;
            if (hints.Count == 0) return;

            var cam = _cam3d.Camera;
            for (int i = 0; i < hints.Count; i++)
            {
                var h = hints[i];
                if (!TryProject(h.OriginPos, 0.8f, out var centerPx)) continue;

                // Project a world-space bearing offset so crescent direction stays exact at any Q/E camera yaw!
                var dirWorld = Vector2.FromAngle(h.Angle);
                var edgeWorld = h.OriginPos + dirWorld * MathF.Max(5.5f, h.OriginRadiusM + 3.2f);
                float eh = _world.Terrain != null ? _world.Terrain.GetHeight(edgeWorld) : 0.0f;
                var edge3 = new Vector3(edgeWorld.X, eh + 0.8f, edgeWorld.Y);
                if (cam.IsPositionBehind(edge3)) continue;
                var edgePx = cam.UnprojectPosition(edge3);

                var sDir = edgePx - centerPx;
                float rPx = Math.Clamp(sDir.Length(), 22.0f * distScale, 92.0f * distScale);
                float sAng = sDir.LengthSquared() > 1.0f ? sDir.Angle() : h.Angle;

                float pulse = 0.84f + 0.16f * MathF.Sin(_simTime * 3.6f + h.SquadId * 1.13f);
                float alpha = Math.Clamp(h.Strength, 0.45f, 1.0f) * pulse;
                var baseCol = h.IsHostile
                    ? new Color(0.92f, 0.22f, 0.16f, 0.88f * alpha)
                    : new Color(0.86f, 0.88f, 0.90f, 0.78f * alpha);
                var glowCol = h.IsHostile
                    ? new Color(0.96f, 0.30f, 0.20f, 0.28f * alpha)
                    : new Color(0.90f, 0.92f, 0.95f, 0.24f * alpha);

                // Feathered tapered CS-style crescent arc + outward-pointing triangle tip
                float halfArc = 0.46f;
                int segs = 12;
                float maxThick = 4.6f * Math.Clamp(distScale, 0.75f, 1.25f);
                for (int s = 0; s < segs; s++)
                {
                    float t0 = (float)s / segs;
                    float t1 = (float)(s + 1) / segs;
                    float tm = 0.5f * (t0 + t1);
                    float taper = MathF.Sin(tm * MathF.PI); // 0 at tips, 1 at center
                    float a0 = sAng - halfArc + t0 * (2.0f * halfArc);
                    float a1 = sAng - halfArc + t1 * (2.0f * halfArc);
                    var p0 = centerPx + Vector2.FromAngle(a0) * rPx;
                    var p1 = centerPx + Vector2.FromAngle(a1) * rPx;
                    DrawLine(p0, p1, new Color(glowCol.R, glowCol.G, glowCol.B, glowCol.A * taper), maxThick * (1.2f + 1.1f * taper), true);
                    DrawLine(p0, p1, new Color(baseCol.R, baseCol.G, baseCol.B, baseCol.A * (0.25f + 0.75f * taper)), MathF.Max(1.2f, maxThick * taper), true);
                }

                var uDir = Vector2.FromAngle(sAng);
                var uSide = new Vector2(-uDir.Y, uDir.X);
                float triSize = 6.2f * Math.Clamp(distScale, 0.75f, 1.25f);
                var tip = centerPx + uDir * (rPx + triSize * 1.45f);
                var bL = centerPx + uDir * (rPx + triSize * 0.25f) + uSide * (triSize * 0.65f);
                var bR = centerPx + uDir * (rPx + triSize * 0.25f) - uSide * (triSize * 0.65f);
                DrawColoredPolygon(new[] { tip, bL, bR }, baseCol);
            }
        }

        private void DrawSquadAndGeneralBadges(Font font, float distScale)
        {
            if (font == null) return;
            bool fogOn = _world.FogOfWarEnabled;
            var k = _world.Kernel;
            var generalsBySquad = new Dictionary<int, GeneralSystem.GeneralInstance>();
            if (_world.Generals != null)
            {
                foreach (var g in _world.Generals.Generals)
                    if (g.Alive && g.SquadId >= 0) generalsBySquad[g.SquadId] = g;
            }

            foreach (var sq in _world.Squads)
            {
                if (!sq.SimActive || _world.GetSquadAliveCount(sq.Id) <= 0) continue;
                bool isPlayer = sq.Faction == FactionDefs.Player;
                bool isAllied = isPlayer || _world.Diplomacy.IsAllied(FactionDefs.Player, sq.Faction);
                if (fogOn && !isAllied)
                {
                    bool anyVis = false;
                    foreach (int sid in sq.SoldierIds)
                        if (k.AliveArr[sid] != 0 && k.VisibilityTierArr[sid] >= VisionDefs.Obscured) { anyVis = true; break; }
                    if (!anyVis) continue;
                }

                var cM = _world.GetSquadCentroid(sq.Id);
                if (!TryProject(cM, 2.3f, out var sp)) continue;

                // 1. Baggage Train / Grain Convoy compact bar + label
                if (sq.IsBaggageTrain || sq.IsGrainConvoy)
                {
                    bool hostileConvoy = sq.IsGrainConvoy && _world.Diplomacy.IsHostile(FactionDefs.Player, sq.Faction);
                    var facCol = FactionDefs.GetMinimapColor(sq.Faction);
                    float bw = 42.0f * Math.Clamp(distScale, 0.8f, 1.15f);
                    float bh = 5.0f;
                    var bp = sp + new Vector2(-bw * 0.5f, -14.0f);
                    float ratio = Math.Clamp(sq.CarriedGrain / MathF.Max(1.0f, sq.MaxCarriedGrain), 0.0f, 1.0f);
                    DrawRect(new Rect2(bp, new Vector2(bw, bh)), new Color(0.08f, 0.07f, 0.06f, 0.85f), true);
                    DrawRect(new Rect2(bp, new Vector2(bw * ratio, bh)), facCol.Lightened(0.18f), true);
                    DrawRect(new Rect2(bp, new Vector2(bw, bh)), new Color(0.85f, 0.76f, 0.55f, 0.70f), false, 1.0f);
                    string lbl = sq.IsBaggageTrain ? $"粮车 {(int)sq.CarriedGrain}" : (hostileConvoy ? $"敌粮! {(int)sq.CarriedGrain}" : $"运粮 {(int)sq.CarriedGrain}");
                    DrawBadgeText(font, sp + new Vector2(0.0f, -18.0f), lbl, facCol.Lightened(0.28f), 11);
                    continue;
                }

                float yOff = -8.0f;
                // 2. General star badge (always crisp & unmistakable!)
                if (generalsBySquad.TryGetValue(sq.Id, out var gen))
                {
                    var gCol = gen.IsPlayerAvatar
                        ? new Color("#FFE47A")
                        : (isPlayer ? new Color("#9CE0FF") : new Color("#FF997A"));
                    string gTag = gen.IsPlayerAvatar && !gen.Name.StartsWith("主帅")
                        ? $"★ 主帅 · {gen.Name}"
                        : $"★ {gen.Name}";
                    DrawBadgeText(font, sp + new Vector2(0.0f, yOff), gTag, gCol, 12);
                    yOff -= 15.0f;
                }

                // 3. Key tactical state pill (only shown when meaningful — zero clutter!)
                string statusTag = null;
                Color statusCol = Colors.White;
                if (sq.IsDeserter) { statusTag = "逃兵!"; statusCol = new Color("#FF6B57"); }
                else if (sq.DominantMoraleState >= 2) { statusTag = "溃逃!"; statusCol = new Color("#FF5644"); }
                else if (_simTime < sq.CampPanicUntil) { statusTag = "惊营!"; statusCol = new Color("#FF8844"); }
                else if (sq.DominantMoraleState == 1) { statusTag = "动摇"; statusCol = new Color("#F2C14E"); }
                else if (sq.IsSleeping) { statusTag = "酣睡 Zzz"; statusCol = new Color("#8EC8F2"); }
                else if (isPlayer && sq.OrderKind == OrderKind.Rest) { statusTag = "休整"; statusCol = new Color("#7CE0A0"); }
                else if (isPlayer && sq.Rations <= GrainLogisticsSystem.LowRationsThreshold) { statusTag = "缺粮!"; statusCol = new Color("#F29248"); }
                else if (isPlayer && sq.IsProvost) { statusTag = "督战"; statusCol = new Color("#ECC256"); }
                else if (isPlayer && sq.IsScouting) { statusTag = "斥候探索"; statusCol = new Color("#8ADBC0"); }

                if (statusTag != null)
                {
                    DrawBadgeText(font, sp + new Vector2(0.0f, yOff), statusTag, statusCol, 11);
                    yOff -= 13.0f;
                }

                // 4. Compact micro stamina bar for selected player squads or exhausted squads
                if (isPlayer && (_selSet.Contains(sq.Id) || sq.StaminaTier >= StaminaSystem.TierTired))
                {
                    float bw = 34.0f;
                    float bh = 3.5f;
                    var bp = sp + new Vector2(-bw * 0.5f, yOff + 6.0f);
                    float stRatio = Math.Clamp(sq.StaminaAvg * 0.01f, 0.0f, 1.0f);
                    var stCol = sq.StaminaTier >= StaminaSystem.TierExhausted ? new Color("#E65C47")
                        : (sq.StaminaTier >= StaminaSystem.TierTired ? new Color("#E8B048") : new Color("#6FD298"));
                    DrawRect(new Rect2(bp, new Vector2(bw, bh)), new Color(0.08f, 0.07f, 0.06f, 0.72f), true);
                    DrawRect(new Rect2(bp, new Vector2(bw * stRatio, bh)), stCol, true);
                }
            }
        }

        private void DrawFortressCues(Font font, float distScale)
        {
            if (font == null || _world.Fortresses == null) return;
            bool fogOn = _world.FogOfWarEnabled;
            foreach (var f in _world.Fortresses.Fortresses)
            {
                if (f.IsCamp) continue;
                if (fogOn && f.OwnerFaction != FactionDefs.Player && !f.Discovered) continue;
                if (!TryProject(f.KeepPos, 4.8f, out var kp)) continue;

                if (f.CaptureProgress > 0.01f)
                {
                    float bw = 56.0f;
                    float bh = 6.0f;
                    var bp = kp + new Vector2(-bw * 0.5f, -20.0f);
                    DrawRect(new Rect2(bp, new Vector2(bw, bh)), new Color(0.08f, 0.07f, 0.06f, 0.85f), true);
                    DrawRect(new Rect2(bp, new Vector2(bw * Math.Clamp(f.CaptureProgress, 0.0f, 1.0f), bh)), new Color("#58B8F0"), true);
                    DrawBadgeText(font, kp + new Vector2(0.0f, -24.0f), $"夺城 {(int)(f.CaptureProgress * 100.0f)}%", new Color("#A6E0FF"), 11);
                }
                if (f.GrainStock <= 0.1f)
                {
                    float pulse = 0.72f + 0.28f * MathF.Sin(_simTime * 5.0f + f.Id);
                    DrawBadgeText(font, kp + new Vector2(0.0f, -38.0f), "城中断粮!", new Color(0.95f, 0.42f, 0.26f, pulse), 12);
                }
            }
        }

        private void DrawWorldEventAndDisciplineCues(Font font, float distScale)
        {
            if (font == null) return;
            if (_world.Discipline != null)
            {
                foreach (var p in _world.Discipline.Pulses)
                {
                    float age = _simTime - p.TimeSec;
                    if (age < 0.0f || age > 2.2f) continue;
                    if (!TryProject(p.Pos, 2.0f + age * 1.6f, out var sp)) continue;
                    float a = 1.0f - age / 2.2f;
                    var col = p.IsExecute ? new Color(0.92f, 0.26f, 0.20f, a) : new Color(0.42f, 0.85f, 0.62f, a);
                    DrawBadgeText(font, sp, p.IsExecute ? "军法正法!" : "收容归队", col, 12);
                }
            }
            if (_world.WorldEvents != null)
            {
                foreach (var c in _world.WorldEvents.ActiveCollusions)
                {
                    if (!TryProject(c.MeetPoint, 3.0f, out var mp)) continue;
                    float bounce = MathF.Abs(MathF.Sin(_simTime * 6.5f)) * 9.0f;
                    var coinPos = mp + new Vector2(0.0f, -14.0f - bounce);
                    DrawCircle(coinPos, 6.5f * Math.Clamp(distScale, 0.8f, 1.2f), new Color("#F5C842", 0.95f));
                    DrawArc(coinPos, 6.5f * Math.Clamp(distScale, 0.8f, 1.2f), 0.0f, Mathf.Tau, 16, new Color("#7A5212", 0.95f), 1.5f, true);
                    DrawBadgeText(font, mp + new Vector2(0.0f, -26.0f), "暗中勾结!", new Color("#FFE07A"), 12);
                }
            }
        }

        private void DrawBadgeText(Font font, Vector2 centerPos, string text, Color col, int fontSize)
        {
            var sz = font.GetStringSize(text, HorizontalAlignment.Left, -1, fontSize);
            var pos = centerPos + new Vector2(-sz.X * 0.5f, 0.0f);
            var bgRect = new Rect2(pos.X - 5.0f, pos.Y - sz.Y + 2.0f, sz.X + 10.0f, sz.Y + 3.0f);
            DrawRect(bgRect, new Color(0.06f, 0.05f, 0.04f, 0.62f * col.A), true);
            DrawString(font, pos + new Vector2(1.0f, 1.0f), text, HorizontalAlignment.Left, -1, fontSize, new Color(0.02f, 0.02f, 0.02f, 0.85f * col.A));
            DrawString(font, pos, text, HorizontalAlignment.Left, -1, fontSize, col);
        }
    }
}
