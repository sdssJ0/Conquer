using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Conquerer.Data;

namespace Conquerer.Sim;

// Optional campaign-to-campaign experience only. Never persist runtime indices or handles.
public sealed record VeteranRoster(int Version, VeteranRoster.Entry[] Soldiers)
{
    public sealed record Entry(string Unit, bool General, float Xp);
    private const int CurrentVersion = 1;
    private const int Limit = 50000;

    private static IEnumerable<(int Id, string Unit, bool General)> Candidates(BattleWorld world)
    {
        var types = UnitDefs.RegisteredTypes();
        foreach (var squad in world.Squads)
        {
            if (squad.Faction != 0) continue;
            foreach (int id in squad.SoldierIds)
            {
                if (world.Kernel.AliveArr[id] == 0) continue;
                yield return (id, types[world.Kernel.UnitTypeIdArr[id]].ToString(),
                    world.Generals.GetGeneralBySoldierId(id) != null);
            }
        }
    }

    public static VeteranRoster Capture(BattleWorld world)
    {
        var list = new List<Entry>();
        foreach (var (id, type, leader) in Candidates(world))
        {
            float xp = world.Kernel.XpArr[id];
            if (xp > 0 && float.IsFinite(xp)) list.Add(new(type, leader, xp));
        }
        list.Sort((a, b) => b.Xp.CompareTo(a.Xp));
        return new(CurrentVersion, list.ToArray());
    }

    private bool Valid => Version == CurrentVersion && Soldiers is { Length: > 0 and <= Limit }
        && Array.TrueForAll(Soldiers, e => e != null && e.Unit is { Length: > 0 and < 128 }
            && float.IsFinite(e.Xp) && e.Xp > 0);

    public bool Save(string path)
    {
        if (!Valid) return false;
        try
        {
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
            File.Move(path + ".tmp", path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static VeteranRoster Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 8 * 1024 * 1024) return null;
            var roster = JsonSerializer.Deserialize<VeteranRoster>(File.ReadAllBytes(path));
            return roster?.Valid == true ? roster : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public int ApplyToFreshArmy(BattleWorld world)
    {
        if (world.TickCount != 0 || !Valid) return 0;
        var slots = new Dictionary<(string, bool), Queue<int>>();
        foreach (var (id, type, leader) in Candidates(world))
        {
            if (world.Kernel.XpArr[id] != 0) return 0;
            if (!slots.TryGetValue((type, leader), out var ids)) slots[(type, leader)] = ids = new();
            ids.Enqueue(id);
        }
        int count = 0;
        foreach (var e in Soldiers)
        {
            if (!slots.TryGetValue((e.Unit, e.General), out var ids) || !ids.TryDequeue(out int id)) continue;
            VeterancySystem.RestoreSoldierVeterancy(world.Kernel, id, e.Xp, VeterancySystem.RankForXp(e.Xp));
            count++;
        }
        return count;
    }
}
