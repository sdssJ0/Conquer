using System;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Layer 1.5 (z_index = 15): Smooth 60fps 2.5D Fog of War overlay (1 Draw Call).
/// Ported from src/render/fog_of_war_layer.gd.
/// </summary>
public partial class FogOfWarLayer : Node2D
{
    public const int FogW = 96;
    public const int FogH = 72;
    public const float CoverPadM = 36.0f;
    public const float ReanchorMarginM = 12.0f;
    public const float WorldSnapM = 8.0f;
    public const float SmoothAlphaPerStep = 0.28f;
    public const ulong MinUploadIntervalMs = 32;

    private const string FogShaderCode = @"
shader_type canvas_item;

#include ""res://assets/shaders/map_fog.gdshaderinc""

uniform vec2 world_origin = vec2(0.0, 0.0);
uniform vec2 world_size = vec2(240.0, 180.0);
uniform vec2 tex_size = vec2(96.0, 72.0);

void fragment() {
	vec2 visibility = texture(TEXTURE, map_fog_uv(UV, tex_size)).rg;
	COLOR = map_fog(visibility, world_origin + UV * world_size);
}
";

    public int TextureUploadCount { get; private set; }

    private Sprite2D _sprite;
    private ShaderMaterial _shaderMat;
    private Image _fogImage;
    private ImageTexture _fogTexture;
    private byte[] _fogBytes = Array.Empty<byte>();

    private bool _hasUploaded;
    private BattleWorld _lastWorld;
    private int _lastVisionVersion = -1;
    private Vector2 _covOrigin = Vector2.Inf;
    private Vector2 _covSize = Vector2.Zero;
    private bool _converged;
    private ulong _lastUploadMs;

    public FogOfWarLayer()
    {
        Name = "FogOfWarLayer";
        ZIndex = RenderConstants.ZFogOfWar;
    }

    public override void _Ready() => EnsureSetup();

    private void EnsureSetup()
    {
        if (_sprite != null) return;
        _fogBytes = new byte[FogW * FogH * 2];
        _fogImage = Image.CreateFromData(FogW, FogH, false, Image.Format.Rg8, _fogBytes);
        _fogTexture = ImageTexture.CreateFromImage(_fogImage);

        var shader = new Shader { Code = FogShaderCode };
        _shaderMat = new ShaderMaterial { Shader = shader };
        _shaderMat.SetShaderParameter("fog_paper", ResourceLoader.Load<Texture2D>("res://assets/terrain/parchment_wash_tex.png"));

        _sprite = new Sprite2D
        {
            Name = "FogSprite",
            Centered = false,
            TextureFilter = TextureFilterEnum.Linear,
            Texture = _fogTexture,
            Material = _shaderMat,
        };
        AddChild(_sprite);
    }

    public Texture2D CanopyTexture() => _fogTexture;

    public Vector4 CanopyCoverage()
    {
        if (_sprite == null || !_sprite.Visible || !_hasUploaded) return Vector4.Zero;
        return new Vector4(_covOrigin.X, _covOrigin.Y, _covSize.X, _covSize.Y);
    }

    public void Sync(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfSizeM, bool isPaused = false)
    {
        EnsureSetup();
        if (world == null || !world.FogOfWarEnabled || world.VisionSystem == null)
        {
            _sprite.Visible = false;
            return;
        }

        _sprite.Visible = true;
        var vs = world.VisionSystem;
        bool worldChanged = !_hasUploaded || _lastWorld != world;
        bool visionChanged = _lastVisionVersion != vs.VisionVersion;

        float halfX = MathF.Max(20.0f, viewHalfSizeM.X);
        float halfY = MathF.Max(20.0f, viewHalfSizeM.Y);
        var reqMin = cameraCenterM - new Vector2(halfX + ReanchorMarginM, halfY + ReanchorMarginM);
        var reqMax = cameraCenterM + new Vector2(halfX + ReanchorMarginM, halfY + ReanchorMarginM);
        var desiredSize = new Vector2(
            MathF.Ceiling((halfX + CoverPadM) * 2.0f / WorldSnapM) * WorldSnapM,
            MathF.Ceiling((halfY + CoverPadM) * 2.0f / WorldSnapM) * WorldSnapM);

        bool needReanchor = worldChanged
            || reqMin.X < _covOrigin.X || reqMin.Y < _covOrigin.Y
            || reqMax.X > (_covOrigin.X + _covSize.X) || reqMax.Y > (_covOrigin.Y + _covSize.Y)
            || MathF.Abs(desiredSize.X - _covSize.X) > 24.0f || MathF.Abs(desiredSize.Y - _covSize.Y) > 24.0f;

        if (!needReanchor && !visionChanged && (isPaused || _converged)) return;

        ulong nowMs = Time.GetTicksMsec();
        if (!needReanchor && !worldChanged && _hasUploaded && (nowMs - _lastUploadMs) < MinUploadIntervalMs)
            return;

        if (needReanchor)
        {
            var rawOrigin = cameraCenterM - desiredSize * 0.5f;
            _covOrigin = new Vector2(
                MathF.Floor(rawOrigin.X / WorldSnapM) * WorldSnapM,
                MathF.Floor(rawOrigin.Y / WorldSnapM) * WorldSnapM);
            _covSize = desiredSize;
        }

        bool forceSnap = needReanchor || worldChanged || isPaused;
        bool dirty = world.Kernel.UpdateFogTextureBuffer(FogW, FogH, _covOrigin, _covSize, SmoothAlphaPerStep, forceSnap);
        _lastWorld = world;
        _lastVisionVersion = vs.VisionVersion;
        if (!dirty && _hasUploaded)
        {
            _converged = true;
            return;
        }
        _converged = forceSnap;
        _fogImage.SetData(FogW, FogH, false, Image.Format.Rg8, world.Kernel.OutFogRg8);
        _fogTexture.Update(_fogImage);
        TextureUploadCount++;
        _lastUploadMs = nowMs;

        const float pxm = RenderConstants.PixelsPerMeter;
        _sprite.Position = _covOrigin * pxm;
        _sprite.Scale = new Vector2((_covSize.X * pxm) / FogW, (_covSize.Y * pxm) / FogH);
        _shaderMat.SetShaderParameter("world_origin", _covOrigin);
        _shaderMat.SetShaderParameter("world_size", _covSize);
        _shaderMat.SetShaderParameter("tex_size", new Vector2(FogW, FogH));
        _hasUploaded = true;
    }
}
