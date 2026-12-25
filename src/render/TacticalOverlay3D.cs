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

        private bool TryProject(Vector2 worldM, float yLift, out Vector2 screenPos)
        {
            var cam = _cam3d.Camera;
            float h = _world.Terrain != null ? _world.Terrain.GetHeight(worldM) : 0.0f;
            if (_world.Fortresses != null && !_world.Fortresses.IsEmpty())
                h = _world.Fortresses.GetEffectiveHeight(worldM, h);
            var p3 = new Vector3(worldM.X, h + yLift, worldM.Y);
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

            DrawBearingCrescents(distScale);
            DrawSquadAndGeneralBadges(font, distScale);
            DrawFortressCues(font, distScale);
            DrawWorldEventAndDisciplineCues(font, distScale);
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
