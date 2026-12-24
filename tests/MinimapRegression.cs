using System;
using Conquerer.Data;
using Conquerer.Sim;
using Conquerer.Ui;
using Godot;

namespace Conquerer.Tests;

public partial class MinimapRegression : SceneTree
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public override void _Initialize()
    {
        using var map = new MinimapControl();
        try
        {
            // Exercise the real texture upload, without starting a gameplay scene.
            map._Ready();
            CheckRaster(map);
            CheckEdgesAndRoads(map);
            CheckMarkers();
            GD.Print("MINIMAP REGRESSION PASSED");
            Quit();
        }
        catch (Exception ex)
        {
            GD.PushError(ex.ToString());
            Quit(1);
        }
    }

    private static void CheckEdgesAndRoads(MinimapControl map)
    {
        var w = new BattleWorld(42) { IsInfiniteWorld = true, FogOfWarEnabled = false };
        var field = w.Terrain;
        field.SetupInfiniteStream(new WorldGen(303));
        w.EnvClock.SetTimeOfDay(0.5f);
        void Sync(int x) => map.Sync(w, new Vector2(x, 0), Vector2.One * 50);

        // A steep step in the last cell requires a probe across the unloaded seam at x = 0.
        var step = new TerrainField.TerrainChunk(new Vector2I(-1, 0));
        for (int i = step.GridN - 1; i < step.HeightGrid.Length; i += step.GridN)
            step.HeightGrid[i] = 6f;
        for (int i = 0; i < step.HeightHalo.Length; i++)
            if (i % step.HaloN >= step.GridN - 1 + TerrainField.ChunkHaloPad) step.HeightHalo[i] = 6f;
        field.AcceptGenerated(step);
        var edge = new TerrainField.TerrainChunk(new Vector2I(2, 0));
        Array.Fill(edge.WaterDepthGrid, 2f);
        field.AcceptGenerated(edge);
        int version = field.ChunkVersion;
        Sync(0);
        Check(map.MapPixel(50, 55).R8 == 98 && map.MapPixel(51, 55).R8 == 216, "cliff seam");
        Sync(24);
        Check(map.SamplesLastSync == 6 * 17 && map.MapPixel(95, 55).R8 == 92 &&
            map.MapPixel(44, 55).R8 == 98, "did not limit work to the exposed strip");
        using var mask = Image.CreateEmpty(130, 130, false, Image.Format.R8);
        mask.Fill(Colors.White);
        field.RoadMasks[step.ChunkCoord] = mask;
        field.RoadRevision++;
        Sync(24);
        Check(map.MapPixel(40, 55).R8 == 238 && map.SamplesLastSync == 17 * 17, "road arrival");
        field.RoadMasks.Clear();
        field.RoadRevision++;
        Sync(24);
        Check(map.MapPixel(40, 55).R8 == 214 && field.ChunkVersion == version, "road removal or seam load");
        field.SetupInfiniteStream(new WorldGen(304));
        Sync(24);
        Check(map.MapPixel(44, 55).R8 == 216 && map.MapPixel(95, 55).R8 == 216, "stale terrain");
    }

    private static void CheckRaster(MinimapControl map)
    {
        var w = new BattleWorld(42) { IsInfiniteWorld = true, FogOfWarEnabled = false };
        var field = w.Terrain;
        field.SetupInfiniteStream(new WorldGen(303));
        w.EnvClock.SetTimeOfDay(0.5f);
        void Sync(float x = 0) => map.Sync(w, new Vector2(x, 0), Vector2.One * 50);
        int version = field.ChunkVersion;
        Sync();
        Check(field.ChunkVersion == version && field.Chunks.Count == 0 && map.SamplesLastSync == 0 &&
            map.MapPixel(55, 55).R8 == 216, "cold minimap generated terrain or failed to show paper");

        var river = new TerrainField.TerrainChunk(Vector2I.Zero);
        Array.Fill(river.WaterDepthGrid, 2f);
        field.AcceptGenerated(river);
        version = field.ChunkVersion;
        int stamp = field.Chunks[Vector2I.Zero].LastAccessStamp;
        Sync();
        Check(map.SamplesLastSync is > 0 and <= 324 && map.MapPixel(55, 55).R8 == 92,
            "resident water did not replace paper on arrival");
        Sync();
        Check(map.SamplesLastSync == 0, "steady view resampled terrain");
        Sync(24);
        Check(map.SamplesLastSync == 0 && map.MapPixel(49, 55).R8 == 92, "overlap lost on pan");
        w.EnvClock.SetSeason(3);
        Sync(24);
        Check(map.MapPixel(49, 55).R8 == 188, "winter did not freeze river");
        w.EnvClock.SetTimeOfDay(0f);
        Sync(24);
        Check(map.MapPixel(49, 55).R8 < 188 && map.SamplesLastSync == 0, "night composite");
        w.FogOfWarEnabled = true;
        Sync(24);
        Check(map.MapPixel(49, 55).R8 == 62, "unexplored land leaked through fog");
        Sync(1200);
        Sync(-2400);
        Check(field.Chunks.Count == 1 && field.ChunkVersion == version &&
            field.Chunks[Vector2I.Zero].LastAccessStamp == stamp, "minimap generated or touched LRU");
    }

    private static void CheckMarkers()
    {
        var w = new BattleWorld(42) { FogOfWarEnabled = true };
        var sq = w.SpawnSquad(1, UnitDefs.Infantry, 3, Vector2.Zero, MathF.PI, 3);
        var k = w.Kernel;
        foreach (int id in sq.SoldierIds) k.VisibilityTierArr[id] = VisionDefs.Hidden;
        Check(!MinimapControl.TrySquadMarker(w, sq, out _, out _), "hidden squad leaked");
        for (int i = 0; i < 2; i++)
        {
            int id = sq.SoldierIds[i];
            k.VisibilityTierArr[id] = VisionDefs.Clear;
            k.PosXArr[id] = 10 + 4 * i;
            k.PosYArr[id] = 2;
        }
        Check(MinimapControl.TrySquadMarker(w, sq, out var center, out int alive) &&
            center == new Vector2(12, 2) && alive == 2, "hidden soldier contributed to marker");
        w.FogOfWarEnabled = false;
        Check(MinimapControl.TrySquadMarker(w, sq, out center, out alive) &&
            center == sq.AnchorPos && alive == 3, "fog-off marker");
    }
}
