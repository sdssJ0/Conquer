using System.Collections.Generic;
using Godot;

namespace Conquerer.Data;

/// <summary>
/// Data-driven unit stat registry loading Inspector-editable UnitDefResource (.tres) assets.
/// Pure data module — zero Node, Input, or rendering dependencies.
/// </summary>
public partial class UnitDefs : RefCounted
{
    public static readonly StringName Infantry = new("infantry");
    public static readonly StringName Archer = new("archer");
    public static readonly StringName Cavalry = new("cavalry");
    public static readonly StringName Spearman = new("spearman");
    public static readonly StringName Mixed = new("mixed");

    // Three sprite families. Gameplay units may share a family.
    public static readonly StringName[] DefaultUnitTypes = { Infantry, Archer, Cavalry };
    public static readonly float[] DensitySpacings = { 1.1f, 1.6f, 2.8f };
    public static readonly string[] DensityLabels = { "紧密阵(1.1m)", "标准阵(1.6m)", "散兵线(2.8m)" };

    private static readonly Dictionary<StringName, string> UnitResourcePaths = new()
    {
        [Infantry] = "res://assets/data/units/infantry.tres",
        [Archer] = "res://assets/data/units/archer.tres",
        [Cavalry] = "res://assets/data/units/cavalry.tres",
        [Spearman] = "res://assets/data/units/spearman.tres",
    };

    private static readonly List<StringName> Types = new(DefaultUnitTypes) { Spearman };
    private static readonly Dictionary<StringName, int> Ids = new()
    {
        [Infantry] = 0,
        [Archer] = 1,
        [Cavalry] = 2,
        [Spearman] = 3,
    };
    private static readonly Dictionary<StringName, UnitDefResource> Cache = new();

    private static void EnsureCache()
    {
        if (Cache.Count > 0)
            return;
        foreach (var (uType, path) in UnitResourcePaths)
        {
            var res = ResourceLoader.Load<UnitDefResource>(path);
            if (res != null)
                Cache[uType] = res;
        }
    }

    public static List<StringName> RegisteredTypes()
    {
        return new List<StringName>(Types);
    }

    public static Godot.Collections.Array<StringName> registered_types()
    {
        var arr = new Godot.Collections.Array<StringName>();
        foreach (var t in Types)
            arr.Add(t);
        return arr;
    }

    public static bool RegisterUnitResource(Resource res)
    {
        EnsureCache();
        if (res is not UnitDefResource udef || udef.type.IsEmpty || udef.type == Mixed)
            return false;
        if (udef.max_hp <= 0f || udef.mass <= 0f || udef.radius <= 0f || udef.attack_interval <= 0f)
            return false;
        if (udef.ranged && (udef.ranged_max <= udef.ranged_min || udef.ranged_min < 0f || udef.projectile_speed <= 0f || udef.ranged_interval <= 0f))
            return false;
        if (!Ids.ContainsKey(udef.type))
        {
            if (Types.Count >= 256)
                return false;
            Ids[udef.type] = Types.Count;
            Types.Add(udef.type);
        }
        Cache[udef.type] = udef;
        return true;
    }

    public static bool register_unit_resource(Resource res) => RegisterUnitResource(res);

    public static UnitDefResource GetDef(StringName unitType)
    {
        EnsureCache();
        if (Cache.TryGetValue(unitType, out var def))
            return def;
        return Cache.TryGetValue(Infantry, out var fallback) ? fallback : null;
    }

    public static UnitDefResource get_def(StringName unitType) => GetDef(unitType);

    public static int GetTypeId(StringName unitType)
    {
        return Ids.TryGetValue(unitType, out int id) ? id : -1;
    }

    public static int get_type_id(StringName unitType) => GetTypeId(unitType);
}
