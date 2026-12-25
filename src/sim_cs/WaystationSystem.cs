using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Capturable roadside flag waystations (路边插旗驿站):
/// - Automatically registered whenever road tiles stream a non-village roadside waystation (!stop.Village).
/// - Starts neutral (OwnerFaction = -1, ivory-grey flag).
/// - When any faction's living troops reach within CaptureRadiusM (uncontested by hostiles),
///   they raise their faction banner and claim ownership.
/// - Player-owned waystations act as permanent live vision outposts (VisionRangeM) until recaptured by an enemy!
/// </summary>
public sealed class WaystationSystem
{
    public const float CaptureRadiusM = 12.5f;
    public const float ContestRadiusM = 15.0f;
    public const float CaptureTimeSec = 1.2f;
    public const float VisionRangeM = 58.0f;

    public sealed class Waystation
    {
        public long Key;
        public Vector2 Center;
        public float Angle;
        public int OwnerFaction = -1; // -1 = neutral
        public int CapturingFaction = -1;
        public float CaptureProgress;
    }

    public readonly List<Waystation> Stations = new();
    private readonly Dictionary<long, Waystation> _byKey = new();
    private float _stepAccum;

    public int Version { get; private set; } = 1;

    public void Reset()
    {
        Stations.Clear();
        _byKey.Clear();
        _stepAccum = 0.0f;
        Version++;
    }

    public static long MakeKey(Vector2 center)
    {
        int qx = (int)MathF.Round(center.X * 0.5f);
        int qy = (int)MathF.Round(center.Y * 0.5f);
        return ((long)qx << 32) | (uint)qy;
    }

    public bool RegisterFromStops(IReadOnlyList<RoadNetwork.Settlement> stops)
    {
        if (stops == null || stops.Count == 0) return false;
        bool added = false;
        for (int i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            if (s == null || s.Village) continue;
            long key = MakeKey(s.Center);
            if (_byKey.ContainsKey(key)) continue;
            // Dedup within 14m in case neighboring road chunks shift slightly
            bool nearDup = false;
            for (int j = 0; j < Stations.Count; j++)
            {
                if (Stations[j].Center.DistanceSquaredTo(s.Center) < 14.0f * 14.0f)
                {
                    nearDup = true;
                    break;
                }
            }
            if (nearDup) continue;

            var ws = new Waystation
            {
                Key = key,
                Center = s.Center,
                Angle = s.Angle,
                OwnerFaction = -1,
            };
            _byKey[key] = ws;
            Stations.Add(ws);
            added = true;
        }
        if (added) Version++;
        return added;
    }

    public int GetOwnerAt(Vector2 center)
    {
        if (_byKey.TryGetValue(MakeKey(center), out var exact)) return exact.OwnerFaction;
        for (int i = 0; i < Stations.Count; i++)
            if (Stations[i].Center.DistanceSquaredTo(center) < 14.0f * 14.0f)
                return Stations[i].OwnerFaction;
        return -1;
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null || Stations.Count == 0) return;
        _stepAccum += dt;
        if (_stepAccum < 0.30f) return;
        float stepDt = _stepAccum;
        _stepAccum = 0.0f;

        var k = world.Kernel;
        bool anyVisionChange = false;
        float capSq = CaptureRadiusM * CaptureRadiusM;
        float contestSq = ContestRadiusM * ContestRadiusM;

        for (int wi = 0; wi < Stations.Count; wi++)
        {
            var ws = Stations[wi];
            int dominantFaction = -1;
            int dominantCount = 0;
            bool contested = false;

            // Fast squad-centroid broadphase -> exact living-soldier check (zero allocations!)
            for (int si = 0; si < world.Squads.Count; si++)
            {
                var sq = world.Squads[si];
                if (!sq.SimActive || sq.IsBaggageTrain || sq.IsGrainConvoy || sq.SoldierIds.Count == 0) continue;
                if (sq.AnchorPos.DistanceSquaredTo(ws.Center) > 42.0f * 42.0f) continue;

                int nearCap = 0;
                int nearContest = 0;
                for (int j = 0; j < sq.SoldierIds.Count; j++)
                {
                    int sid = sq.SoldierIds[j];
                    if (k.AliveArr[sid] == 0) continue;
                    float dx = k.PosXArr[sid] - ws.Center.X;
                    float dy = k.PosYArr[sid] - ws.Center.Y;
                    float dSq = dx * dx + dy * dy;
                    if (dSq <= capSq) nearCap++;
                    else if (dSq <= contestSq) nearContest++;
                }
                if (nearCap == 0 && nearContest == 0) continue;

                int fac = sq.Faction;
                if (dominantFaction < 0)
                {
                    if (nearCap > 0)
                    {
                        dominantFaction = fac;
                        dominantCount = nearCap;
                    }
                }
                else if (fac == dominantFaction)
                {
                    dominantCount += nearCap;
                }
                else if (world.Diplomacy != null && world.Diplomacy.IsHostile(dominantFaction, fac))
                {
                    contested = true;
                    break;
                }
            }

            if (contested || dominantFaction < 0 || dominantCount <= 0)
            {
                ws.CaptureProgress = MathF.Max(0.0f, ws.CaptureProgress - stepDt * 0.5f);
                if (ws.CaptureProgress <= 0.0f) ws.CapturingFaction = -1;
                continue;
            }

            if (dominantFaction == ws.OwnerFaction)
            {
                ws.CaptureProgress = 0.0f;
                ws.CapturingFaction = -1;
                continue;
            }

            if (ws.CapturingFaction != dominantFaction)
            {
                ws.CapturingFaction = dominantFaction;
                ws.CaptureProgress = 0.0f;
            }
            ws.CaptureProgress += stepDt / CaptureTimeSec;
            if (ws.CaptureProgress >= 1.0f)
            {
                int prevOwner = ws.OwnerFaction;
                ws.OwnerFaction = dominantFaction;
                ws.CapturingFaction = -1;
                ws.CaptureProgress = 0.0f;
                Version++;

                bool nowPlayer = dominantFaction == FactionDefs.Player;
                bool wasPlayer = prevOwner == FactionDefs.Player;
                if (nowPlayer)
                {
                    world.PostTacticalNotice("已占领路边驿站，获得周边常驻视野");
                    anyVisionChange = true;
                }
                else if (wasPlayer)
                {
                    world.PostTacticalNotice("己方驿站遭敌军占领，周边视野中断！");
                    anyVisionChange = true;
                }
            }
        }

        if (anyVisionChange)
            world.RefreshVision();
    }
}
