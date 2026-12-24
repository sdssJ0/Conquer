using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Layer 3 (z_index = 30): GPU-instanced dynamic entity batch renderer.
/// Renders all soldiers, damaged-only HP bars, and analytic arrows/shadows with zero per-entity _draw().
/// Ported from src/render/entity_batch_layer.gd.
/// </summary>
public partial class EntityBatchLayer : Node2D
{
    public const int MaxArrows = 1024;
    public const int InitialCapacity = 64;

    [Export] public float ArrowArcRatio { get; set; } = 0.14f;
    [Export(PropertyHint.Range, "0.0,0.07")] public float UnitTintVariation { get; set; } = 0.035f;
    [Export(PropertyHint.Range, "0.0,0.30")] public float OrderRippleDelay { get; set; } = 0.16f;

    public SpriteRegistry SpriteRegistry { get; private set; }
    public Dictionary<StringName, MultiMeshInstance2D> Batches { get; } = new();
    public int UploadCount { get; private set; }
    public int SkippedPausedSyncs { get; private set; }
    public int SkippedRestingInstances { get; private set; }

    private readonly HashSet<StringName> _soldierBatchKeys = new();
    private long _lastViewVersion = -1;
    private Vector4[] _orders = Array.Empty<Vector4>();
    private int _terrainStamp = -1;
    private float _tintStamp = -1.0f;

    private bool _hasSyncedOnce;
    private BattleWorld _lastWorld;
    private int _lastTickCount = -1;
    private int _lastAliveCount = -1;
    private int _lastSoldiersSize = -1;
    private int _lastSquadsSize = -1;
    private int _lastRosterVersion = -1;
    private bool _lastFog;
    private int _lastVisionVersion = -1;
    private int _lastStructureVersion = -1;
    private int _lastCullKey;

    private float _arrowClock = -1.0f;
    private int _arrowCullKey;
    private BattleWorld _arrowWorld;
    private int _arrowTick = -1;
    private int _arrowCount;

    private readonly EntityBuffers _buffers = new();
    private readonly Shader _arrowShader = ResourceLoader.Load<Shader>("res://vfx/shaders/minimal_combat_vfx.gdshader");
    private readonly Shader _unitPoseShader = ResourceLoader.Load<Shader>("res://assets/shaders/unit_melee_pose.gdshader");

    // Ordered like SimKernel.SpriteFamily. Unit type IDs may be extended independently.
    private static readonly StringName[] SoldierKeys =
        { UnitDefs.Infantry, UnitDefs.Archer, UnitDefs.Cavalry, UnitDefs.Spearman };

    private static readonly Color[] UnitColors = FactionDefs.BuildUnitColorPalette(
        RenderConstants.ColorMoraleShakenTint, RenderConstants.ColorMoraleRoutTint);

    private static readonly Vector4 HealthLayout = new(
        RenderConstants.HpBarWidthPx, RenderConstants.HpBarBgHeightPx,
        RenderConstants.HpBarFgHeightPx, RenderConstants.HpBarOffsetYPx);

    private static readonly Color[] HealthColors =
    {
        RenderConstants.ColorHpBg, RenderConstants.ColorHpLow,
        RenderConstants.ColorHpMid, RenderConstants.ColorHpHigh,
    };

    public EntityBatchLayer()
    {
        Name = "EntityBatchLayer";
        ZIndex = RenderConstants.ZEntityBatch;
    }

    public void Setup(SpriteRegistry registry) => SpriteRegistry = registry;

    public MultiMeshInstance2D GetBatch(StringName key) => Batches.GetValueOrDefault(key);

    public int GetTotalVisibleSoldiers()
    {
        int total = 0;
        foreach (var key in _soldierBatchKeys)
            if (Batches.TryGetValue(key, out var mmi) && mmi?.Multimesh != null)
                total += mmi.Multimesh.VisibleInstanceCount;
        return total;
    }

    public void Sync(BattleWorld world, InteractionState selectionState = null, bool isPaused = false,
        Rect2 cullRectM = default, float renderTime = -1.0f)
    {
        if (world == null)
        {
            HideAllBatches();
            _hasSyncedOnce = false;
            _arrowClock = -1.0f;
            return;
        }
        SpriteRegistry ??= new SpriteRegistry();

        bool useCull = cullRectM.Size.X > 0.0f && cullRectM.Size.Y > 0.0f;
        int cullKey = 0;
        if (useCull)
        {
            cullKey = HashCode.Combine(
                (int)MathF.Floor(cullRectM.Position.X * 0.25f),
                (int)MathF.Floor(cullRectM.Position.Y * 0.25f),
                (int)MathF.Ceiling(cullRectM.End.X * 0.25f),
                (int)MathF.Ceiling(cullRectM.End.Y * 0.25f));
        }

        if (world.FogOfWarEnabled != _lastFog || world.RosterVersion != _lastRosterVersion)
            _arrowClock = -1.0f;
        SyncProjectiles(world, cullRectM, renderTime, cullKey);

        var kernel = world.Kernel;
        bool commanderFogDim = world.VisionSystem != null && world.VisionSystem.IsCommanderVisionOnly(world);
        int curVisVer = commanderFogDim ? world.VisionSystem.VisionVersion : -1;
        if (_hasSyncedOnce
            && kernel.ViewVersion == _lastViewVersion
            && world == _lastWorld
            && world.RosterVersion == _lastRosterVersion
            && world.FogOfWarEnabled == _lastFog
            && curVisVer == _lastVisionVersion
            && world.TerrainVersion == _terrainStamp && UnitTintVariation == _tintStamp
            && world.TickCount == _lastTickCount
            && world.AliveCount == _lastAliveCount
            && kernel.SoldierCount == _lastSoldiersSize
            && world.Squads.Count == _lastSquadsSize
            && world.StructureVersion == _lastStructureVersion
            && cullKey == _lastCullKey)
        {
            if (isPaused) SkippedPausedSyncs++;
            return;
        }

        _lastViewVersion = kernel.ViewVersion;
        _lastVisionVersion = curVisVer;
        _terrainStamp = world.TerrainVersion;
        _tintStamp = UnitTintVariation;
        SkippedRestingInstances = 0;
        _hasSyncedOnce = true;
        _lastWorld = world;
        _lastRosterVersion = world.RosterVersion;
        _lastFog = world.FogOfWarEnabled;
        _lastTickCount = world.TickCount;
        _lastAliveCount = world.AliveCount;
        _lastSoldiersSize = kernel.SoldierCount;
        _lastSquadsSize = world.Squads.Count;
        _lastStructureVersion = world.StructureVersion;
        _lastCullKey = cullKey;
        UploadCount++;

        const float pxm = RenderConstants.PixelsPerMeter;
        if (_orders.Length != world.Squads.Count) _orders = new Vector4[world.Squads.Count];
        for (int i = 0; i < world.Squads.Count; i++)
        {
            var sq = world.Squads[i];
            var dir = sq.VisualOrderDir.Rotated(-sq.FinalFacing);
            int si = (uint)sq.SimIndex < (uint)_orders.Length ? sq.SimIndex : i;
            _orders[si] = new Vector4(dir.X, dir.Y, sq.VisualOrderAt, sq.IdleSleep ? 1.0f : 0.0f);
        }

        var counts = _buffers.PrepareDirect(kernel, cullRectM, world.FogOfWarEnabled, _orders,
            world.SimTime, OrderRippleDelay, pxm,
            (world.Terrain != null && !world.Terrain.IsFlat) ? world.TerrainVersion : -1, world.Terrain, commanderFogDim);

        for (int typeId = 0; typeId < SoldierKeys.Length; typeId++)
        {
            var key = SoldierKeys[typeId];
            int cnt = counts[typeId];
            if (cnt == 0)
            {
                if (Batches.TryGetValue(key, out var existing)) existing.Multimesh.VisibleInstanceCount = 0;
                continue;
            }
            _soldierBatchKeys.Add(key);
            var mm = EnsureBatchCapacity(key, cnt, QuadSizeForKey(key), 1);
            _buffers.UploadUnits(typeId, mm, UnitColors, pxm, UnitTintVariation);
        }
        SkippedRestingInstances = _buffers.SkippedResting;

        if (_buffers.HealthCount > 0)
        {
            var bars = EnsureBatchCapacity(SpriteRegistry.KeyHpBar, _buffers.HealthCount * 2, RenderConstants.QuadSizeHpBar, 2);
            _buffers.UploadHealth(bars, HealthLayout, HealthColors);
        }
        else if (Batches.TryGetValue(SpriteRegistry.KeyHpBar, out var hpBatch))
        {
            hpBatch.Multimesh.VisibleInstanceCount = 0;
        }
    }

    private void SyncProjectiles(BattleWorld world, Rect2 cull, float renderTime, int cullKey)
    {
        Batches.TryGetValue(SpriteRegistry.KeyArrow, out var batch);
        int activeProj = world.Flights.Active.Count;
        if (activeProj == 0)
        {
            _arrowCount = 0;
            if (batch != null) batch.Multimesh.VisibleInstanceCount = 0;
            return;
        }
        float clock = renderTime >= 0.0f ? renderTime : world.SimTime;
        if (clock == _arrowClock && cullKey == _arrowCullKey && world == _arrowWorld
            && activeProj == _arrowCount && world.TickCount == _arrowTick)
            return;
        _arrowClock = clock; _arrowCullKey = cullKey; _arrowWorld = world; _arrowTick = world.TickCount; _arrowCount = activeProj;

        bool fog = world.FogOfWarEnabled && world.VisionSystem != null;
        int visibleCount = _buffers.PrepareArrowsDirect(world.Flights, cull, MaxArrows,
            fog ? world.VisionSystem : null, fog ? VisionDefs.ObscuredThreshold : 0.0);
        if (visibleCount == 0)
        {
            if (batch != null) batch.Multimesh.VisibleInstanceCount = 0;
            return;
        }
        batch ??= CreateArrowPool();
        var mm = batch.Multimesh;
        int needed = visibleCount * 2;
        if (needed > mm.InstanceCount) mm.InstanceCount = NextPow2(needed);
        _buffers.UploadArrows(mm, MathF.Max(0.0f, clock - world.SimTime), RenderConstants.PixelsPerMeter, ArrowArcRatio);
    }

    private MultiMeshInstance2D CreateArrowPool()
    {
        var batch = new MultiMeshInstance2D
        {
            Name = "ArrowVFXPool",
            ZIndex = 6,
            Material = new ShaderMaterial { Shader = _arrowShader },
            Multimesh = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform2D,
                UseColors = true,
                UseCustomData = true,
                Mesh = new QuadMesh { Size = new Vector2(2.0f, 2.0f) },
                InstanceCount = InitialCapacity,
                VisibleInstanceCount = 0,
            },
        };
        Batches[SpriteRegistry.KeyArrow] = batch;
        AddChild(batch);
        return batch;
    }

    private MultiMesh EnsureBatchCapacity(StringName key, int requiredCount, Vector2 quadSize, int localZ)
    {
        if (!Batches.TryGetValue(key, out var mmi) || mmi == null)
        {
            mmi = CreateBatch(key, Math.Max(InitialCapacity, NextPow2(requiredCount)), quadSize, localZ);
            Batches[key] = mmi;
            AddChild(mmi);
            return mmi.Multimesh;
        }
        var mm = mmi.Multimesh;
        if (requiredCount > mm.InstanceCount) mm.InstanceCount = NextPow2(requiredCount);
        return mm;
    }

    private MultiMeshInstance2D CreateBatch(StringName key, int capacity, Vector2 quadSize, int localZ)
    {
        var mmi = new MultiMeshInstance2D
        {
            Name = "Batch_" + key,
            ZAsRelative = true,
            ZIndex = localZ,
            TextureFilter = TextureFilterEnum.LinearWithMipmaps,
            Texture = SpriteRegistry.GetTexture(key),
        };
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform2D,
            UseColors = true,
            UseCustomData = localZ == 1,
            Mesh = new QuadMesh { Size = quadSize },
            InstanceCount = capacity,
            VisibleInstanceCount = 0,
        };
        if (localZ == 1)
        {
            var mat = new ShaderMaterial { Shader = _unitPoseShader };
            mat.SetShaderParameter("pixels_per_meter", RenderConstants.PixelsPerMeter);
            mat.SetShaderParameter("quad_width", quadSize.X);
            mat.SetShaderParameter("spear_batch", key == UnitDefs.Spearman);
            mat.SetShaderParameter("pigment_masks", mmi.Texture.HasMeta("unit_pigments"));
            mmi.Material = mat;
        }
        mmi.Multimesh = mm;
        return mmi;
    }

    private void HideAllBatches()
    {
        foreach (var mmi in Batches.Values)
            if (mmi?.Multimesh != null) mmi.Multimesh.VisibleInstanceCount = 0;
    }

    private static Vector2 QuadSizeForKey(StringName key)
    {
        if (key == SpriteRegistry.KeyInfantry || key == UnitDefs.Spearman) return RenderConstants.QuadSizeInfantry;
        if (key == SpriteRegistry.KeyArcher) return RenderConstants.QuadSizeArcher;
        if (key == SpriteRegistry.KeyCavalry) return RenderConstants.QuadSizeCavalry;
        if (key == SpriteRegistry.KeyHpBar) return RenderConstants.QuadSizeHpBar;
        return RenderConstants.QuadSizeDefaultUnit;
    }

    private static int NextPow2(int v)
    {
        if (v <= InitialCapacity) return InitialCapacity;
        int cap = InitialCapacity;
        while (cap < v) cap <<= 1;
        return cap;
    }
}
