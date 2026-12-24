using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Layer 1 (z_index = 10): Semi-static modular fortification layer with per-fortress frustum culling.
/// Ported from src/render/structure_layer.gd.
/// </summary>
public partial class StructureLayer : Node2D
{
    public static readonly Vector2 ShadowOffsetPx = new(5.0f, 5.0f);
    public const string TexDir = "res://assets/textures/fortress/";

    private static readonly Dictionary<string, Texture2D> TexCache = new();
    private static Shader _wallShader;
    private static Shader _cloudShader;

    public int LastStructureVersion { get; private set; } = -1;
    public int RedrawCount { get; private set; }
    public int VisibleFortressCount { get; private set; }

    private BattleWorld _world;
    private bool _external3DShadows;
    private readonly Dictionary<int, FortressVisualNode> _fortNodes = new();
    private readonly List<int> _staleIds = new();

    public void SetExternal3DShadows(bool enabled)
    {
        if (_external3DShadows == enabled) return;
        _external3DShadows = enabled;
        foreach (var fn in _fortNodes.Values) fn.SetExternal3DShadows(enabled);
    }

    private static Shader WallShader => _wallShader ??= ResourceLoader.Load<Shader>("res://fortress/shaders/fortress_wall.gdshader");
    private static Shader CloudShader => _cloudShader ??= ResourceLoader.Load<Shader>("res://assets/shaders/structure_cloud.gdshader");

    public static Texture2D GetTex(string filename)
    {
        if (TexCache.TryGetValue(filename, out var cached)) return cached;
        string resPath = TexDir + filename;
        Texture2D tex = null;
        if (ResourceLoader.Exists(resPath) && ResourceLoader.Load(resPath) is Texture2D loaded)
            tex = loaded;
        if (tex == null)
        {
            string absPath = ProjectSettings.GlobalizePath(resPath);
            if (FileAccess.FileExists(absPath))
            {
                var img = new Image();
                if (img.Load(absPath) == Error.Ok)
                {
                    img.GenerateMipmaps();
                    tex = ImageTexture.CreateFromImage(img);
                }
            }
        }
        TexCache[filename] = tex;
        return tex;
    }

    public partial class FortressVisualNode : Node2D
    {
        private const float GatePassageFraction = 0.37f;
        public FortressSystem.Fortress FortRef;
        public FortressSystem FsysRef;
        private MeshInstance2D _wall;
        private MeshInstance2D _wallShadow;
        private bool _external3DShadows;
        private readonly List<int> _wallState = new();

        public void SetExternal3DShadows(bool enabled)
        {
            if (_external3DShadows == enabled) return;
            _external3DShadows = enabled;
            if (_wallShadow != null) _wallShadow.Visible = !enabled;
            if (_wall != null) _wall.Visible = !enabled;
            QueueRedraw();
        }

        public FortressVisualNode()
        {
            Material = new ShaderMaterial { Shader = CloudShader };
            TextureFilter = TextureFilterEnum.LinearWithMipmaps;
        }

        public void Rebuild(FortressSystem.Fortress f, FortressSystem fsys)
        {
            bool newFort = FortRef != f;
            FortRef = f;
            FsysRef = fsys;
            if (f.Layout != null && !f.Layout.IsEmpty)
            {
                if (_wall == null)
                {
                    _wallShadow = MakeWallPass(true);
                    _wallShadow.Visible = !_external3DShadows;
                    _wall = MakeWallPass(false);
                    _wall.Visible = !_external3DShadows;
                }
                var nextState = new List<int>(f.WallSegmentIds.Count);
                foreach (int id in f.WallSegmentIds)
                {
                    var seg = fsys.WallSegments[id];
                    if (seg.Kind != FortressSystem.KindGate && !seg.IsBreached) nextState.Add(id);
                }
                bool changed = newFort || nextState.Count != _wallState.Count;
                if (!changed)
                {
                    for (int i = 0; i < nextState.Count; i++)
                        if (nextState[i] != _wallState[i]) { changed = true; break; }
                }
                if (changed)
                {
                    var mesh = BuildWallMesh(f, fsys);
                    _wall.Mesh = mesh;
                    _wallShadow.Mesh = mesh;
                    _wallState.Clear();
                    _wallState.AddRange(nextState);
                }
            }
            else if (_wall != null)
            {
                _wall.Mesh = null;
                _wallShadow.Mesh = null;
                _wallState.Clear();
            }
            QueueRedraw();
        }

        private MeshInstance2D MakeWallPass(bool shadow)
        {
            var shader = new ShaderMaterial { Shader = WallShader };
            shader.SetShaderParameter("shadow_pass", shadow);
            var node = new MeshInstance2D { Material = shader, ShowBehindParent = true };
            AddChild(node);
            return node;
        }

        private static ArrayMesh BuildWallMesh(FortressSystem.Fortress f, FortressSystem fsys)
        {
            var verts = new List<Vector2>();
            var uvs = new List<Vector2>();
            var colors = new List<Color>();
            var indices = new List<int>();
            const float px = RenderConstants.PixelsPerMeter;
            const float aaPad = 0.36f;
            const float towerOverlap = 0.22f;

            var intactTowers = new HashSet<Vector2>();
            foreach (int id in f.WallSegmentIds)
            {
                var t = fsys.WallSegments[id];
                if (t.Kind == FortressSystem.KindTower && !t.IsBreached) intactTowers.Add(t.Center);
            }
            foreach (int id in f.WallSegmentIds)
            {
                var seg = fsys.WallSegments[id];
                if (seg.IsBreached || seg.Kind != FortressSystem.KindWall) continue;
                var n = seg.OutwardNormal;
                var tangent = Vector2.FromAngle(seg.Angle);
                float lead = intactTowers.Contains(seg.WallJointStart) ? towerOverlap : 0.0f;
                float tail = intactTowers.Contains(seg.WallJointEnd) ? towerOverlap : 0.0f;
                var start = seg.Center - tangent * (seg.HalfLength + lead);
                var end = seg.Center + tangent * (seg.HalfLength + tail);
                float halfW = seg.HalfThickness;
                var offset = n * (halfW + aaPad);
                int b = verts.Count;
                verts.Add((start - offset) * px); verts.Add((end - offset) * px);
                verts.Add((end + offset) * px); verts.Add((start + offset) * px);
                float u0 = seg.WallRunStart - lead;
                float u1 = seg.WallRunStart + 2.0f * seg.HalfLength + tail;
                float v = aaPad / (2.0f * halfW);
                uvs.Add(new Vector2(u0, -v)); uvs.Add(new Vector2(u1, -v));
                uvs.Add(new Vector2(u1, 1.0f + v)); uvs.Add(new Vector2(u0, 1.0f + v));
                var data = new Color(n.X * 0.5f + 0.5f, n.Y * 0.5f + 0.5f, seg.IsParapet ? 1.0f : 0.0f, 2.0f * halfW / 6.0f);
                for (int i = 0; i < 4; i++) colors.Add(data);
                indices.Add(b); indices.Add(b + 1); indices.Add(b + 2);
                indices.Add(b); indices.Add(b + 2); indices.Add(b + 3);
            }
            var mesh = new ArrayMesh();
            if (verts.Count > 0)
            {
                var arrays = new Godot.Collections.Array();
                arrays.Resize((int)Mesh.ArrayType.Max);
                arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
                arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
                arrays[(int)Mesh.ArrayType.Color] = colors.ToArray();
                arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();
                mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            }
            return mesh;
        }

        public override void _Draw()
        {
            if (FortRef == null || FsysRef == null) return;
            var f = FortRef;
            var fsys = FsysRef;
            const float pxm = RenderConstants.PixelsPerMeter;
            if (_external3DShadows)
            {
                // In Option A Diorama Mode, 3D stone walls/battlements/ramps/roofs render in LightingProxy3D (Z=13).
                // Keep only the subtle tactical Keep capture ring on the ground.
                if (!f.IsCamp)
                    DrawArc(f.KeepPos * pxm, f.KeepRadius * pxm, 0.0f, MathF.Tau, 48, new Color(1.0f, 0.96f, 0.86f, 0.30f), 1.4f, true);
                return;
            }
            if (f.Layout != null && !f.Layout.IsEmpty)
            {
                DrawGenerated(f, fsys, pxm);
                return;
            }

            var texWall = GetTex("wall_curtain_tile.png");
            var texTowerSq = GetTex("tower_square_bastion.png");
            var texTowerOct = GetTex("tower_octagonal.png");
            var texGate = GetTex("gate_intact.png");
            var texGateOpen = GetTex("gate_open.png");
            var texBreach = GetTex("wall_breach_rubble.png");
            var texRamp = GetTex("ramp_stone_stairs.png");
            var texLadder = GetTex("siege_ladder.png");
            var texKeep = GetTex("keep_plinth.png");
            var texShield = GetTex("keep_emblem_shield.png");
            var texHouseTerra = GetTex("house_roof_terracotta.png");
            var texHouseSlate = GetTex("house_roof_slate.png");

            if (!f.IsCamp) DrawCourtyardHouses(f, fsys, pxm, texHouseTerra, texHouseSlate);
            DrawKeepBase(f, pxm, texKeep, texShield);
            if (f.IsCamp) return;

            if (!_external3DShadows)
            {
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = fsys.WallSegments[segId];
                    if (!seg.IsBreached)
                        DrawColoredPolygon(ScaleOffsetPoly(seg.GetCornersWorld(), pxm, ShadowOffsetPx), RenderConstants.ColorWallShadow);
                }
            }
            foreach (int rId in f.RampIds)
            {
                var r = fsys.Ramps[rId];
                if (r.Active && !r.IsLadder) DrawStoneRamp(r, pxm, texRamp);
            }
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = fsys.WallSegments[segId];
                if (seg.IsBreached) DrawRubbleBreach(seg, pxm, texBreach);
            }
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = fsys.WallSegments[segId];
                if (!seg.IsBreached && seg.Kind == FortressSystem.KindWall) DrawWallSegment(seg, pxm, texWall);
            }
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = fsys.WallSegments[segId];
                if (!seg.IsBreached && seg.Kind == FortressSystem.KindGate)
                    DrawGateSegment(seg, pxm, seg.IsGateOpen && texGateOpen != null ? texGateOpen : texGate);
            }
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = fsys.WallSegments[segId];
                if (!seg.IsBreached && seg.Kind == FortressSystem.KindTower)
                    DrawTowerSegment(seg, pxm, (f.Tier >= 3 && texTowerOct != null) ? texTowerOct : texTowerSq);
            }
            foreach (int rId in f.RampIds)
            {
                var r = fsys.Ramps[rId];
                if (r.Active && r.IsLadder) DrawSiegeLadder(r, pxm, texLadder);
            }
            DrawSetTransform(Vector2.Zero, 0.0f, Vector2.One);
        }

        private void DrawGenerated(FortressSystem.Fortress f, FortressSystem fsys, float pxm)
        {
            var rubble = GetTex("wall_breach_rubble.png");
            DrawKeepBase(f, pxm, GetTex("keep_plinth.png"), GetTex("keep_emblem_shield.png"));
            foreach (var b in f.Layout.Buildings)
                DrawTexturedBox(b.Pos * pxm, b.Angle, b.Size * pxm, FortressKit.GetModule(4 + b.VariantIdx));
            foreach (int id in f.RampIds)
            {
                var ramp = fsys.Ramps[id];
                if (!ramp.Active) continue;
                if (ramp.IsLadder) DrawSiegeLadder(ramp, pxm, GetTex("siege_ladder.png"));
                else DrawTexturedBox(((ramp.StartPos + ramp.EndPos) * 0.5f) * pxm, ramp.GetDir().Angle(),
                    new Vector2(ramp.GetLength(), 2.0f * ramp.HalfWidth) * pxm, FortressKit.GetModule(3));
            }
            foreach (int id in f.WallSegmentIds)
            {
                var seg = fsys.WallSegments[id];
                if (seg.IsBreached) DrawRubbleBreach(seg, pxm, rubble);
                else if (seg.Kind == FortressSystem.KindGate)
                {
                    var gatehouse = FortressKit.GetModule(2);
                    if (gatehouse != null) DrawGeneratedGate(seg, gatehouse, pxm);
                    else DrawGateSegment(seg, pxm, GetTex("gate_intact.png"));
                }
                else if (seg.Kind == FortressSystem.KindTower)
                {
                    var size = Vector2.One * seg.HalfLength * MathF.Sqrt(8.0f) * pxm;
                    var p = seg.Center * pxm;
                    if (!_external3DShadows)
                        DrawCircle(p + new Vector2(0.55f, 0.65f) * pxm, size.X * 0.45f, RenderConstants.ColorWallShadow);
                    DrawTexturedBox(p, 0.0f, size, FortressKit.GetModule(seg.IsHeavyTower ? 1 : 0));
                }
            }
        }

        private void DrawGeneratedGate(FortressSystem.WallSegment gate, AtlasTexture module, float pxm)
        {
            var region = module.Region;
            float halfPassage = gate.HalfLength * pxm;
            float wing = gate.GateWingWidth * pxm;
            float height = (2.0f * gate.HalfThickness + 4.6f) * pxm;
            float sourceX = region.Position.X;
            float targetX = -halfPassage - wing;
            float sourceWing = region.Size.X * (1.0f - GatePassageFraction) * 0.5f;
            float s0 = sourceWing, s1 = region.Size.X - 2.0f * sourceWing, s2 = sourceWing;
            float t0 = wing, t1 = 2.0f * halfPassage, t2 = wing;

            DrawSetTransform(gate.Center * pxm, gate.OutwardNormal.Angle() - MathF.PI * 0.5f, Vector2.One);
            DrawTextureRectRegion(module.Atlas, new Rect2(targetX, -height * 0.5f, t0, height), new Rect2(sourceX, region.Position.Y, s0, region.Size.Y), Colors.White, false, false);
            sourceX += s0; targetX += t0;
            if (gate.IsGateOpen)
            {
                // Seamless sandy archway road matching fortress_modular_kit.png (#B89470) + two intact timber double-doors swung wide open inward (-Y)!
                float roadH = height;
                float passH = 2.0f * gate.HalfThickness * pxm;
                var outlineCol = new Color("#423325");
                DrawRect(new Rect2(targetX, -roadH * 0.5f, t1, roadH), new Color("#B89470", 0.98f), true);
                DrawRect(new Rect2(targetX + 3.0f, -roadH * 0.5f, MathF.Max(2.0f, t1 - 6.0f), roadH), new Color("#C7A683", 0.55f), true);
                DrawLine(new Vector2(targetX, -roadH * 0.5f), new Vector2(targetX, roadH * 0.5f), outlineCol, 2.0f);
                DrawLine(new Vector2(targetX + t1, -roadH * 0.5f), new Vector2(targetX + t1, roadH * 0.5f), outlineCol, 2.0f);
                DrawLine(new Vector2(targetX, -passH * 0.5f), new Vector2(targetX + t1, -passH * 0.5f), new Color(outlineCol, 0.50f), 1.6f);
                DrawLine(new Vector2(targetX, passH * 0.5f), new Vector2(targetX + t1, passH * 0.5f), new Color(outlineCol, 0.50f), 1.6f);

                float leafW = MathF.Max(4.5f, t1 * 0.14f);
                float leafLen = MathF.Max(12.0f, passH * 0.88f);
                var woodCol = new Color("#8A5C3B");
                var leftLeaf = new[]
                {
                    new Vector2(targetX + 1.0f, 1.0f), new Vector2(targetX + 1.0f + leafW, 1.0f),
                    new Vector2(targetX + 1.0f + leafW * 1.45f, -leafLen), new Vector2(targetX + 1.0f + leafW * 0.45f, -leafLen),
                };
                var rightLeaf = new[]
                {
                    new Vector2(targetX + t1 - 1.0f, 1.0f), new Vector2(targetX + t1 - 1.0f - leafW, 1.0f),
                    new Vector2(targetX + t1 - 1.0f - leafW * 1.45f, -leafLen), new Vector2(targetX + t1 - 1.0f - leafW * 0.45f, -leafLen),
                };
                DrawColoredPolygon(leftLeaf, woodCol);
                DrawPolyline(new[] { leftLeaf[0], leftLeaf[1], leftLeaf[2], leftLeaf[3], leftLeaf[0] }, outlineCol, 2.0f);
                DrawCircle(new Vector2(targetX + 2.5f, 0.0f), 3.0f, outlineCol);
                DrawColoredPolygon(rightLeaf, woodCol);
                DrawPolyline(new[] { rightLeaf[0], rightLeaf[1], rightLeaf[2], rightLeaf[3], rightLeaf[0] }, outlineCol, 2.0f);
                DrawCircle(new Vector2(targetX + t1 - 2.5f, 0.0f), 3.0f, outlineCol);
            }
            else
            {
                DrawTextureRectRegion(module.Atlas, new Rect2(targetX, -height * 0.5f, t1, height), new Rect2(sourceX, region.Position.Y, s1, region.Size.Y), Colors.White, false, false);
            }
            sourceX += s1; targetX += t1;
            DrawTextureRectRegion(module.Atlas, new Rect2(targetX, -height * 0.5f, t2, height), new Rect2(sourceX, region.Position.Y, s2, region.Size.Y), Colors.White, false, false);
            DrawSetTransform(Vector2.Zero, 0.0f, Vector2.One);
        }

        private void DrawTexturedBox(Vector2 centerPx, float angle, Vector2 sizePx, Texture2D tex, Color? modulate = null)
        {
            if (tex == null) return;
            DrawSetTransform(centerPx, angle, Vector2.One);
            DrawTextureRect(tex, new Rect2(-sizePx * 0.5f, sizePx), false, modulate ?? Colors.White);
            DrawSetTransform(Vector2.Zero, 0.0f, Vector2.One);
        }

        private void DrawKeepBase(FortressSystem.Fortress f, float pxm, Texture2D texKeep, Texture2D texShield)
        {
            var kPx = f.KeepPos * pxm;
            float rPx = f.KeepRadius * pxm;
            if (f.IsCamp)
            {
                DrawArc(kPx, rPx, 0.0f, Mathf.Tau, 32, new Color(new Color("#6C8A78"), 0.45f), 1.8f, true);
                float tentW = 3.2f * pxm, tentH = 2.2f * pxm;
                var tRect = new Rect2(kPx - new Vector2(tentW * 0.5f, tentH * 0.5f), new Vector2(tentW, tentH));
                DrawRect(new Rect2(tRect.Position + new Vector2(3.0f, 3.0f), tRect.Size), new Color(0, 0, 0, 0.14f), true);
                DrawRect(tRect, new Color(new Color("#EAE2D1"), 0.92f), true);
                DrawRect(tRect, RenderConstants.ColorWallOutline, false, 1.6f);
                DrawLine(new Vector2(tRect.Position.X + 2.0f, kPx.Y), new Vector2(tRect.End.X - 2.0f, kPx.Y), new Color(new Color("#B8A88E"), 0.9f), 1.4f, true);
                return;
            }
            DrawArc(kPx, rPx, 0.0f, Mathf.Tau, 36, RenderConstants.ColorKeepRing, 1.8f, true);
            float sqSz = 5.6f * pxm;
            DrawRect(new Rect2(kPx - new Vector2(sqSz * 0.5f, sqSz * 0.5f) + new Vector2(4.0f, 4.0f), new Vector2(sqSz, sqSz)), RenderConstants.ColorWallShadow, true);
            if (texKeep != null) DrawTexturedBox(kPx, 0.0f, new Vector2(sqSz, sqSz), texKeep);
            else DrawRect(new Rect2(kPx - new Vector2(sqSz * 0.5f, sqSz * 0.5f), new Vector2(sqSz, sqSz)), new Color(new Color("#D8D1C4"), 0.85f), true);

            var flagCol = FactionDefs.GetColor(f.OwnerFaction);
            if (texShield != null) DrawTexturedBox(kPx, 0.0f, new Vector2(3.1f * pxm, 3.1f * pxm), texShield, flagCol.Lightened(0.15f));
            else DrawCircle(kPx, 5.2f, flagCol);
        }

        private void DrawCourtyardHouses(FortressSystem.Fortress f, FortressSystem fsys, float pxm, Texture2D texTerra, Texture2D texSlate)
        {
            float innerX = f.WidthM * 0.5f - 6.8f, innerY = f.HeightM * 0.5f - 6.2f;
            if (innerX < 6.0f || innerY < 5.0f) return;
            long baseSeed = (f.Id * 9176L) ^ (f.MacroCell.X * 73856093L) ^ (f.MacroCell.Y * 19349663L);
            Vector2[] quadSigns = { new(-1, -1), new(1, -1), new(1, 1), new(-1, 1) };
            for (int qIdx = 0; qIdx < 4; qIdx++)
            {
                var qs = quadSigns[qIdx];
                int clusterCnt = f.Tier >= 2 ? 3 : 2;
                for (int hI = 0; hI < clusterCnt; hI++)
                {
                    long hHash = baseSeed ^ (qIdx * 4999L) ^ (hI * 15485863L);
                    hHash = (hHash ^ (hHash >> 13)) * 1274126177L;
                    float u1 = ((hHash >> 8) & 255) / 255.0f;
                    float u2 = ((hHash >> 16) & 255) / 255.0f;
                    float u3 = ((hHash >> 24) & 255) / 255.0f;
                    float rx = qs.X * Mathf.Lerp(innerX * 0.58f, innerX * 0.90f, hI == 0 ? u1 : 1.0f - u1 * 0.55f);
                    float ry = qs.Y * Mathf.Lerp(innerY * 0.54f, innerY * 0.86f, hI == 0 ? u2 : 0.35f + u2 * 0.55f);
                    var housePos = f.Center + new Vector2(rx, ry);
                    if (housePos.DistanceTo(f.KeepPos) < f.KeepRadius + 3.4f) continue;
                    bool blocked = false;
                    foreach (int rId in f.RampIds)
                        if (fsys.Ramps[rId].ContainsPoint(housePos, 3.2f, 2.8f)) { blocked = true; break; }
                    if (blocked) continue;
                    float wM = Mathf.Lerp(3.4f, 4.8f, u3), dM = Mathf.Lerp(2.3f, 3.1f, u1);
                    bool useTerra = ((hHash >> 2) & 3) != 0;
                    float rotA = hI == 2 ? MathF.Atan2(-qs.Y, -qs.X) + MathF.PI * 0.25f : ((hHash & 1) != 0 ? MathF.PI * 0.5f : 0.0f);
                    var texH = useTerra ? texTerra : texSlate;
                    var szPx = new Vector2(wM * pxm, dM * pxm);
                    var cPx = housePos * pxm;
                    DrawSetTransform(cPx + new Vector2(3.0f, 3.0f), rotA, Vector2.One);
                    DrawRect(new Rect2(-szPx * 0.5f, szPx), new Color(0, 0, 0, 0.14f), true);
                    DrawSetTransform(Vector2.Zero, 0.0f, Vector2.One);
                    if (texH != null) DrawTexturedBox(cPx, rotA, szPx, texH);
                }
            }
        }

        private void DrawWallSegment(FortressSystem.WallSegment seg, float pxm, Texture2D texWall)
        {
            var cPx = seg.Center * pxm;
            float lenPx = seg.HalfLength * 2.0f * pxm, thickPx = seg.HalfThickness * 2.0f * pxm;
            if (texWall == null) { DrawColoredPolygon(ScalePoly(seg.GetCornersWorld(), pxm), new Color("#CCC7BC")); return; }
            float drawAngle = seg.OutwardNormal.Angle() + MathF.PI * 0.5f;
            var texSz = texWall.GetSize();
            float aspect = texSz.Y > 0.0f ? texSz.X / MathF.Max(1.0f, texSz.Y) : 1.0f;
            int nTiles = Math.Max(1, (int)MathF.Round(lenPx / MathF.Max(1.0f, thickPx * aspect)));
            float tileW = lenPx / nTiles, startX = -lenPx * 0.5f, halfT = thickPx * 0.5f;
            DrawSetTransform(cPx, drawAngle, Vector2.One);
            for (int i = 0; i < nTiles; i++)
                DrawTextureRect(texWall, new Rect2(startX + i * tileW, -halfT, tileW + 0.5f, thickPx), false);
            DrawSetTransform(Vector2.Zero, 0.0f, Vector2.One);
        }

        private void DrawTowerSegment(FortressSystem.WallSegment seg, float pxm, Texture2D tex) =>
            DrawTexturedBox(seg.Center * pxm, seg.Angle, new Vector2(seg.HalfLength * 2.35f * pxm, seg.HalfThickness * 2.35f * pxm), tex);
        private void DrawGateSegment(FortressSystem.WallSegment seg, float pxm, Texture2D tex) =>
            DrawTexturedBox(seg.Center * pxm, seg.OutwardNormal.Angle() - MathF.PI * 0.5f, new Vector2(seg.HalfLength * 2.28f * pxm, seg.HalfThickness * 2.30f * pxm), tex);
        private void DrawRubbleBreach(FortressSystem.WallSegment seg, float pxm, Texture2D tex) =>
            DrawTexturedBox(seg.Center * pxm, seg.Angle, new Vector2(seg.HalfLength * 2.15f * pxm, seg.HalfThickness * 2.25f * pxm), tex);
        private void DrawStoneRamp(FortressSystem.WallRamp r, float pxm, Texture2D tex) =>
            DrawTexturedBox(((r.StartPos + r.EndPos) * 0.5f) * pxm, r.GetDir().Angle(), new Vector2(r.GetLength() * pxm, r.HalfWidth * 2.0f * pxm), tex);
        private void DrawSiegeLadder(FortressSystem.WallRamp r, float pxm, Texture2D tex)
        {
            var midPx = ((r.StartPos + r.EndPos) * 0.5f) * pxm;
            DrawColoredPolygon(ScaleOffsetPoly(r.GetCornersWorld(), pxm, new Vector2(3.0f, 3.0f)), new Color(0, 0, 0, 0.14f));
            DrawTexturedBox(midPx, r.GetDir().Angle() + MathF.PI * 0.5f, new Vector2(r.HalfWidth * 1.9f * pxm, r.GetLength() * 1.06f * pxm), tex);
        }

        private static Vector2[] ScalePoly(Vector2[] ptsM, float pxm)
        {
            var outPts = new Vector2[ptsM.Length];
            for (int i = 0; i < ptsM.Length; i++) outPts[i] = ptsM[i] * pxm;
            return outPts;
        }

        private static Vector2[] ScaleOffsetPoly(Vector2[] ptsM, float pxm, Vector2 offsetPx)
        {
            var outPts = new Vector2[ptsM.Length];
            for (int i = 0; i < ptsM.Length; i++) outPts[i] = ptsM[i] * pxm + offsetPx;
            return outPts;
        }
    }

    public StructureLayer()
    {
        Name = "StructureLayer";
        ZIndex = RenderConstants.ZStructure;
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
    }

    public void Sync(BattleWorld world, Vector2 cameraCenterM = default, Vector2? viewHalfSizeM = null)
    {
        if (world == null) return;
        var half = viewHalfSizeM ?? new Vector2(200.0f, 200.0f);
        var fsys = world.Fortresses;
        bool rebuilt = false;
        if (world.StructureVersion != LastStructureVersion || _world != world)
        {
            _world = world;
            LastStructureVersion = world.StructureVersion;
            rebuilt = true;
            RedrawCount++;
            RebuildFortressNodes(fsys);
        }
        var ext = half + new Vector2(18.0f, 18.0f);
        var viewRect = new Rect2(cameraCenterM - ext, ext * 2.0f);
        int visCnt = 0;
        foreach (var fnode in _fortNodes.Values)
        {
            bool isVis = fnode.FortRef != null && viewRect.Intersects(fnode.FortRef.Bounds);
            if (fnode.Visible != isVis) fnode.Visible = isVis;
            if (isVis) visCnt++;
        }
        VisibleFortressCount = visCnt;
        if (rebuilt) QueueRedraw();
    }

    private void RebuildFortressNodes(FortressSystem fsys)
    {
        if (fsys == null || fsys.Fortresses.Count == 0)
        {
            foreach (var fn in _fortNodes.Values) fn.QueueFree();
            _fortNodes.Clear();
            return;
        }
        var aliveIds = new HashSet<int>();
        foreach (var f in fsys.Fortresses)
        {
            aliveIds.Add(f.Id);
            if (!_fortNodes.TryGetValue(f.Id, out var fnode))
            {
                fnode = new FortressVisualNode { Name = $"Fortress_{f.Id}" };
                fnode.SetExternal3DShadows(_external3DShadows);
                AddChild(fnode);
                _fortNodes[f.Id] = fnode;
            }
            fnode.Rebuild(f, fsys);
        }
        _staleIds.Clear();
        foreach (int fid in _fortNodes.Keys) if (!aliveIds.Contains(fid)) _staleIds.Add(fid);
        foreach (int sid in _staleIds)
        {
            _fortNodes[sid].QueueFree();
            _fortNodes.Remove(sid);
        }
    }
}
