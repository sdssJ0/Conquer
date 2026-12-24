using System;
using System.Collections.Generic;
using System.IO;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Audio;

/// <summary>
/// Real-recorded CC0 Ancient Battlefield Audio Engine with Total War / Mount &amp; Blade style mixing:
/// - 3-Bus Godot AudioServer architecture:
///   * Master: soft AudioEffectLimiter (zero clipping even with 2,000 soldiers clashing)
///   * BattleWorld: dynamic zoom-linked AudioEffectLowPassFilter + outdoor valley AudioEffectReverb
///   * BattleUI: crisp dry war drums, scrolls, bells, and clicks
/// - Multi-variation Round-Robin sample pools (zero machine-gun repetition) + subtle pitch/gain humanization
/// - Loads .ogg via AudioStreamOggVorbis and 16-bit PCM .wav directly from res://assets/audio/ (works immediately in Editor &amp; headless)
/// </summary>
public partial class BattleAudioEngine : Node
{
    public enum SfxKind
    {
        OrderMove = 0,
        OrderForceMarch = 1,
        OrderSprint = 2,
        OrderAttack = 3,
        OrderCamp = 4,
        ArrowVolley = 5,
        SwordClash = 6,
        ShieldBlock = 7,
        CavalryCharge = 8,
        GateOpen = 9,
        GateClose = 10,
        WallSiege = 11,
        WarcryHorn = 12,
        CourierAlert = 13,
        EventScroll = 14,
        GameOverGong = 15,
        UiClick = 16,
        CoinTrade = 17,
        StepDirt = 18,
        StepGrass = 19,
        StepHard = 20,
        WaterSplash = 21,
        ArmorMarch = 22,
        ClothStealth = 23,
        CavalryHooves = 24,
        HorseNeigh = 25,
    }

    private const int KindCount = 26;
    private const int WorldPoolSize = 18;
    private const int UiPoolSize = 6;
    private const string AudioDir = "res://assets/audio/";
    private const string BusWorld = "BattleWorld";
    private const string BusUi = "BattleUI";
    private const string BusAmbient = "BattleAmbient";

    public bool Muted { get; private set; }
    public float MasterVolumeDb { get; set; } = -4.0f;

    private readonly AudioStream[][] _banks = new AudioStream[KindCount][];
    private readonly int[] _roundRobin = new int[KindCount];
    private readonly float[] _lastPlayedAt = new float[KindCount];
    private readonly float[] _cooldowns =
    {
        0.09f, // OrderMove
        0.13f, // OrderForceMarch
        0.18f, // OrderSprint
        0.16f, // OrderAttack
        0.18f, // OrderCamp
        0.11f, // ArrowVolley
        0.07f, // SwordClash
        0.10f, // ShieldBlock
        0.26f, // CavalryCharge
        0.24f, // GateOpen
        0.24f, // GateClose
        0.18f, // WallSiege
        0.55f, // WarcryHorn
        0.35f, // CourierAlert
        0.20f, // EventScroll
        0.80f, // GameOverGong
        0.045f, // UiClick
        0.22f, // CoinTrade
        0.14f, // StepDirt
        0.14f, // StepGrass
        0.14f, // StepHard
        0.22f, // WaterSplash
        0.34f, // ArmorMarch
        0.38f, // ClothStealth
        0.22f, // CavalryHooves
        3.20f, // HorseNeigh
    };

    private readonly AudioStreamPlayer[] _worldPool = new AudioStreamPlayer[WorldPoolSize];
    private readonly AudioStreamPlayer[] _uiPool = new AudioStreamPlayer[UiPoolSize];
    private AudioStreamPlayer _rainPlayer;
    private AudioEffectLowPassFilter _worldLowPass;
    private AudioEffectReverb _worldReverb;
    private int _worldCursor;
    private int _uiCursor;

    private Vector2 _listenerCenterM;
    private float _listenerZoom = 0.7f;
    private float _wallTime;
    private float _footStepTimer;
    private float _cavStepTimer;
    private int _footStepParity;
    private readonly Dictionary<int, float> _cavMoveDuration = new();
    private readonly HashSet<int> _cavSeenThisTick = new();
    private readonly Random _rng = new(9021);
    private bool _initialized;

    public int LoadedBankCount
    {
        get
        {
            int c = 0;
            foreach (var b in _banks) if (b != null && b.Length > 0) c++;
            return c;
        }
    }

    public int TotalLoadedSamples
    {
        get
        {
            int c = 0;
            foreach (var b in _banks) if (b != null) c += b.Length;
            return c;
        }
    }

    public override void _Ready()
    {
        Name = "BattleAudioEngine";
        EnsureInitialized();
    }

    public void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;

        SetupAudioBuses();
        LoadSampleBanks();

        for (int i = 0; i < WorldPoolSize; i++)
        {
            var p = new AudioStreamPlayer { Name = $"WorldVoice{i}", Bus = BusWorld, VolumeDb = -10.0f };
            AddChild(p);
            _worldPool[i] = p;
        }
        for (int i = 0; i < UiPoolSize; i++)
        {
            var p = new AudioStreamPlayer { Name = $"UiVoice{i}", Bus = BusUi, VolumeDb = -8.0f };
            AddChild(p);
            _uiPool[i] = p;
        }

        var rainStream = LoadStream("rain_loop.ogg", loopOgg: true);
        _rainPlayer = new AudioStreamPlayer
        {
            Name = "AmbientRain",
            Bus = BusAmbient,
            Stream = rainStream,
            VolumeDb = -40.0f,
        };
        AddChild(_rainPlayer);
    }

    private void SetupAudioBuses()
    {
        // Master hard limiter to prevent digital clipping during massive battles
        int masterIdx = AudioServer.GetBusIndex("Master");
        if (masterIdx >= 0 && !BusHasEffect<AudioEffectHardLimiter>(masterIdx))
        {
            AudioServer.AddBusEffect(masterIdx, new AudioEffectHardLimiter
            {
                CeilingDb = -1.2f,
                PreGainDb = 0.0f,
                Release = 0.08f,
            });
        }

        // World Combat bus: zoom-responsive LowPass + Outdoor Valley Reverb
        int worldIdx = EnsureBus(BusWorld);
        if (worldIdx >= 0)
        {
            if (!BusHasEffect<AudioEffectLowPassFilter>(worldIdx))
            {
                _worldLowPass = new AudioEffectLowPassFilter { CutoffHz = 9500.0f, Resonance = 0.5f };
                AudioServer.AddBusEffect(worldIdx, _worldLowPass);
            }
            else
            {
                for (int e = 0; e < AudioServer.GetBusEffectCount(worldIdx); e++)
                    if (AudioServer.GetBusEffect(worldIdx, e) is AudioEffectLowPassFilter lpf) { _worldLowPass = lpf; break; }
            }

            if (!BusHasEffect<AudioEffectReverb>(worldIdx))
            {
                _worldReverb = new AudioEffectReverb
                {
                    RoomSize = 0.56f,
                    Damping = 0.66f,
                    Spread = 0.85f,
                    Dry = 0.86f,
                    Wet = 0.22f,
                };
                AudioServer.AddBusEffect(worldIdx, _worldReverb);
            }
            else
            {
                for (int e = 0; e < AudioServer.GetBusEffectCount(worldIdx); e++)
                    if (AudioServer.GetBusEffect(worldIdx, e) is AudioEffectReverb rev) { _worldReverb = rev; break; }
            }
        }

        // UI & Command bus: clean with tiny warm room feel
        int uiIdx = EnsureBus(BusUi);
        if (uiIdx >= 0 && !BusHasEffect<AudioEffectReverb>(uiIdx))
        {
            AudioServer.AddBusEffect(uiIdx, new AudioEffectReverb
            {
                RoomSize = 0.28f,
                Damping = 0.78f,
                Dry = 0.94f,
                Wet = 0.08f,
            });
        }

        // Ambient weather bus
        int ambIdx = EnsureBus(BusAmbient);
        if (ambIdx >= 0 && !BusHasEffect<AudioEffectLowPassFilter>(ambIdx))
            AudioServer.AddBusEffect(ambIdx, new AudioEffectLowPassFilter { CutoffHz = 4200.0f });
    }

    private static int EnsureBus(string name)
    {
        int idx = AudioServer.GetBusIndex(name);
        if (idx >= 0) return idx;
        idx = AudioServer.BusCount;
        AudioServer.AddBus(idx);
        AudioServer.SetBusName(idx, name);
        AudioServer.SetBusSend(idx, "Master");
        return idx;
    }

    private static bool BusHasEffect<T>(int busIdx) where T : AudioEffect
    {
        int cnt = AudioServer.GetBusEffectCount(busIdx);
        for (int i = 0; i < cnt; i++)
            if (AudioServer.GetBusEffect(busIdx, i) is T) return true;
        return false;
    }

    private void LoadSampleBanks()
    {
        LoadBank(SfxKind.OrderMove, "war_drum_move.wav", "wood_tap_1.ogg");
        LoadBank(SfxKind.OrderForceMarch, "war_drum_march.wav");
        LoadBank(SfxKind.OrderSprint, "war_drum_sprint.wav");
        LoadBank(SfxKind.OrderAttack, "sword_unsheathe_1.wav", "sword_unsheathe_2.wav", "gong_1.ogg");
        LoadBank(SfxKind.OrderCamp, "wood_tap_1.ogg", "wood_tap_2.ogg", "wood_tap_3.ogg");
        LoadBank(SfxKind.ArrowVolley, "bow_release.wav", "arrow_swish_1.wav", "arrow_swish_2.wav", "arrow_swish_3.wav");
        LoadBank(SfxKind.SwordClash,
            "sword_clash_1.ogg", "sword_clash_2.ogg", "sword_clash_3.ogg",
            "sword_clash_4.ogg", "sword_clash_5.ogg", "sword_clash_6.ogg",
            "sword_swing_1.ogg", "sword_swing_2.ogg");
        LoadBank(SfxKind.ShieldBlock, "shield_hit_1.ogg", "shield_hit_2.ogg", "shield_hit_3.ogg", "shield_hit_4.ogg", "armor_rattle.wav");
        LoadBank(SfxKind.CavalryCharge, "horse_trot.ogg", "wall_slam_2.ogg");
        LoadBank(SfxKind.GateOpen, "gate_open_1.ogg", "gate_open_2.ogg");
        LoadBank(SfxKind.GateClose, "gate_close_1.ogg", "gate_close_2.ogg");
        LoadBank(SfxKind.WallSiege, "wall_slam_1.ogg", "wall_slam_2.ogg", "wall_slam_3.ogg");
        LoadBank(SfxKind.WarcryHorn, "war_horn_1.ogg", "war_horn_2.ogg");
        LoadBank(SfxKind.CourierAlert, "bell_1.ogg", "bell_2.ogg", "bell_3.ogg");
        LoadBank(SfxKind.EventScroll, "paper_1.ogg", "paper_2.ogg", "paper_3.ogg");
        LoadBank(SfxKind.GameOverGong, "gong_1.ogg", "gong_2.ogg");
        LoadBank(SfxKind.UiClick, "ui_click_1.ogg", "ui_click_2.ogg");
        LoadBank(SfxKind.CoinTrade, "coin_1.wav", "coin_2.wav");
        LoadBank(SfxKind.StepDirt, "step_dirt_1.wav", "step_dirt_2.wav", "step_dirt_3.wav", "step_dirt_4.wav");
        LoadBank(SfxKind.StepGrass, "step_grass_1.wav", "step_grass_2.wav", "step_grass_3.wav", "step_grass_4.wav");
        LoadBank(SfxKind.StepHard, "step_hard_1.wav", "step_hard_2.wav", "step_hard_3.wav", "step_hard_4.wav");
        LoadBank(SfxKind.WaterSplash, "water_splash_1.ogg", "water_splash_2.ogg");
        LoadBank(SfxKind.ArmorMarch, "armor_march.wav", "armor_rattle.wav");
        LoadBank(SfxKind.ClothStealth, "cloth_stealth.wav");
        LoadBank(SfxKind.CavalryHooves, "horse_trot.ogg");
        LoadBank(SfxKind.HorseNeigh, "horse_neigh_1.ogg");
    }

    private void LoadBank(SfxKind kind, params string[] filenames)
    {
        var list = new List<AudioStream>(filenames.Length);
        foreach (string fn in filenames)
        {
            var s = LoadStream(fn, loopOgg: false);
            if (s != null) list.Add(s);
        }
        _banks[(int)kind] = list.ToArray();
    }

    private static AudioStream LoadStream(string filename, bool loopOgg)
    {
        string resPath = AudioDir + filename;
        string globalPath = ProjectSettings.GlobalizePath(resPath);

        if (filename.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(globalPath))
            {
                var ogg = AudioStreamOggVorbis.LoadFromFile(globalPath);
                if (ogg != null)
                {
                    if (loopOgg) ogg.Loop = true;
                    return ogg;
                }
            }
            if (ResourceLoader.Exists(resPath))
            {
                var loaded = ResourceLoader.Load<AudioStream>(resPath);
                if (loaded is AudioStreamOggVorbis ov && loopOgg) ov.Loop = true;
                return loaded;
            }
            return null;
        }

        if (filename.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(globalPath))
            {
                var wav = LoadWav16FromFile(globalPath);
                if (wav != null) return wav;
            }
            if (ResourceLoader.Exists(resPath))
                return ResourceLoader.Load<AudioStream>(resPath);
        }
        return null;
    }

    private static AudioStreamWav LoadWav16FromFile(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 44) return null;
            if (bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F') return null;

            int pos = 12;
            int channels = 1;
            int sampleRate = 44100;
            int bitsPerSample = 16;
            byte[] pcmData = null;

            while (pos + 8 <= bytes.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
                int size = BitConverter.ToInt32(bytes, pos + 4);
                pos += 8;
                if (size < 0 || pos + size > bytes.Length) break;

                if (id == "fmt " && size >= 16)
                {
                    channels = BitConverter.ToInt16(bytes, pos + 2);
                    sampleRate = BitConverter.ToInt32(bytes, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(bytes, pos + 14);
                }
                else if (id == "data")
                {
                    pcmData = new byte[size];
                    Buffer.BlockCopy(bytes, pos, pcmData, 0, size);
                    break;
                }
                pos += size + (size & 1);
            }
            if (pcmData == null || bitsPerSample != 16) return null;

            return new AudioStreamWav
            {
                Format = AudioStreamWav.FormatEnum.Format16Bits,
                MixRate = sampleRate,
                Stereo = channels >= 2,
                Data = pcmData,
            };
        }
        catch
        {
            return null;
        }
    }

    public void SetMuted(bool muted)
    {
        Muted = muted;
        if (Muted)
        {
            foreach (var p in _worldPool) p?.Stop();
            foreach (var p in _uiPool) p?.Stop();
            _rainPlayer?.Stop();
        }
    }

    public bool ToggleMute()
    {
        SetMuted(!Muted);
        return Muted;
    }

    public void UpdateListener(BattleWorld world, Vector2 cameraCenterM, float zoom, bool simRunning, float dt)
    {
        _wallTime += dt;
        _listenerCenterM = cameraCenterM;
        _listenerZoom = MathF.Max(0.14f, zoom);

        if (!_initialized) return;

        // Total War style perspective filtering: zooming out rolls off harsh high-end steel & widens outdoor valley reverb
        float zoomT = Math.Clamp((_listenerZoom - 0.20f) / 1.40f, 0.0f, 1.0f);
        if (_worldLowPass != null)
            _worldLowPass.CutoffHz = Mathf.Lerp(2800.0f, 15500.0f, zoomT);
        if (_worldReverb != null)
            _worldReverb.Wet = Mathf.Lerp(0.36f, 0.14f, zoomT);

        // Multi-state army marching soundscape (stealth / normal / force march / sprint + road/grass/snow/water)
        if (simRunning && !Muted && world != null)
            StepMarchingSoundscape(world, dt);

        // Ambient real rain loop only during rain (never harsh white noise in clear weather!)
        if (_rainPlayer == null || _rainPlayer.Stream == null) return;
        bool isRaining = !Muted && simRunning && world?.EnvClock != null
            && world.EnvClock.WeatherState == (int)WorldClock.Weather.Rain
            && world.EnvClock.GetSeasonIndex() != (int)WorldClock.Season.Winter;

        if (!isRaining)
        {
            if (_rainPlayer.Playing)
            {
                _rainPlayer.VolumeDb = Mathf.Lerp(_rainPlayer.VolumeDb, -46.0f, Math.Clamp(dt * 4.0f, 0.0f, 1.0f));
                if (_rainPlayer.VolumeDb <= -42.0f) _rainPlayer.Stop();
            }
            return;
        }

        if (!_rainPlayer.Playing)
        {
            _rainPlayer.VolumeDb = -38.0f;
            _rainPlayer.Play();
        }
        _rainPlayer.VolumeDb = Mathf.Lerp(_rainPlayer.VolumeDb, -19.0f + MasterVolumeDb * 0.5f, Math.Clamp(dt * 2.5f, 0.0f, 1.0f));
    }

    private void StepMarchingSoundscape(BattleWorld world, float dt)
    {
        if (Muted || !_initialized || world == null) return;
        float hearRadius = 92.0f / Math.Clamp(_listenerZoom, 0.35f, 1.35f);
        float hearSq = hearRadius * hearRadius;
        var k = world.Kernel;
        var terrain = world.Terrain;
        bool frozenRiver = world.EnvClock != null && world.EnvClock.IsRiverFrozen();
        bool snowy = world.EnvClock != null && world.EnvClock.GetSeasonIndex() == (int)WorldClock.Season.Winter;

        int footCount = 0;
        int footMode = -1; // 0=stealth, 1=normal, 2=forceMarch, 3=sprint
        Vector2 footPos = Vector2.Zero;
        float footBestDistSq = float.PositiveInfinity;
        int footSurface = 0; // 0=dirt, 1=grass/snow, 2=road/wall, 3=water

        int cavCount = 0;
        int cavMode = -1;
        Vector2 cavPos = Vector2.Zero;
        float cavBestDistSq = float.PositiveInfinity;
        bool cavWater = false;

        _cavSeenThisTick.Clear();
        bool cmdVisionOnly = world.FogOfWarEnabled && world.VisionSystem != null && world.VisionSystem.IsCommanderVisionOnly(world);

        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.IsSleeping || sq.OrderKind == OrderKind.Rest) continue;
            var pos = world.GetSquadCentroid(sq.Id);
            float dSq = pos.DistanceSquaredTo(_listenerCenterM);
            if (dSq > hearSq) continue;
            if (cmdVisionOnly && sq.Faction != 0 && world.VisionSystem.SampleClarityWorld(pos) < 0.05f) continue;

            // Count actually moving visible mounted & foot soldiers accurately per soldier!
            int movingFoot = 0;
            int movingCav = 0;
            bool fogOn = world.FogOfWarEnabled && sq.Faction != 0;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                if (fogOn && k.VisibilityTierArr[sid] < Conquerer.Data.VisionDefs.Obscured) continue;
                float vx = k.VelXArr[sid], vy = k.VelYArr[sid];
                if (vx * vx + vy * vy >= 0.45f)
                {
                    if (k.IsUnitMounted(k.UnitTypeIdArr[sid])) movingCav++;
                    else movingFoot++;
                }
            }

            // Track cavalry start & stop transitions for subtle horse neigh / snort audio!
            if (movingCav > 0)
            {
                _cavSeenThisTick.Add(sq.Id);
                if (!_cavMoveDuration.TryGetValue(sq.Id, out float prevDur))
                {
                    _cavMoveDuration[sq.Id] = dt;
                    PlayWorld(SfxKind.HorseNeigh, pos, 115.0f, -12.0f, 0.06f, 1.04f);
                }
                else
                {
                    _cavMoveDuration[sq.Id] = prevDur + dt;
                }
            }
            else if (_cavMoveDuration.TryGetValue(sq.Id, out float stoppedAfter))
            {
                _cavMoveDuration.Remove(sq.Id);
                if (stoppedAfter >= 1.10f)
                    PlayWorld(SfxKind.HorseNeigh, pos, 110.0f, -13.8f, 0.05f, 0.87f);
            }

            if (movingFoot <= 0 && movingCav <= 0) continue;

            int mode = sq.IsNightRaiding ? 0 : (sq.Sprint ? 3 : (sq.ForceMarch ? 2 : 1));
            bool inWater = terrain != null && !frozenRiver && terrain.GetWaterDepth(pos) > TerrainField.ShallowWaterMin;

            if (movingCav > 0)
            {
                cavCount += movingCav;
                if (mode > cavMode || (mode == cavMode && dSq < cavBestDistSq))
                {
                    cavMode = mode;
                    cavPos = pos;
                    cavBestDistSq = dSq;
                    cavWater = inWater;
                }
            }
            if (movingFoot > 0)
            {
                footCount += movingFoot;
                if (mode > footMode || (mode == footMode && dSq < footBestDistSq))
                {
                    footMode = mode;
                    footPos = pos;
                    footBestDistSq = dSq;
                    if (inWater) footSurface = 3;
                    else if (terrain != null && (terrain.RoadSpeed(pos) > 1.04f || (world.Fortresses != null && world.Fortresses.IsOnWallTop(pos))))
                        footSurface = 2;
                    else if (snowy || (terrain != null && terrain.IsInForest(pos)))
                        footSurface = 1;
                    else
                        footSurface = 0;
                }
            }
        }

        // Clean up tracked cavalry squads that left hearing range or died
        if (_cavMoveDuration.Count > _cavSeenThisTick.Count)
        {
            var stale = new List<int>();
            foreach (int id in _cavMoveDuration.Keys)
                if (!_cavSeenThisTick.Contains(id)) stale.Add(id);
            foreach (int id in stale) _cavMoveDuration.Remove(id);
        }

        // 1. Infantry multi-state marching cadence
        if (footCount > 0)
        {
            _footStepTimer -= dt;
            if (_footStepTimer <= 0.0f)
            {
                _footStepParity++;
                float cadence = footMode switch
                {
                    0 => 0.64f, // Stealth NightRaid
                    2 => 0.29f, // Force March
                    3 => 0.20f, // Sprint
                    _ => 0.42f, // Normal March
                };
                _footStepTimer = cadence * (0.92f + (float)_rng.NextDouble() * 0.16f);

                float massDb = Math.Clamp(MathF.Log2(MathF.Max(1.0f, footCount)) * 0.72f, 0.0f, 4.5f);
                float stateDb = footMode switch { 0 => -17.5f, 2 => -9.0f, 3 => -6.8f, _ => -11.8f };
                float basePitch = footMode switch { 0 => 0.86f, 2 => 1.08f, 3 => 1.18f, _ => 0.98f };

                SfxKind stepKind = footSurface switch
                {
                    3 => SfxKind.WaterSplash,
                    2 => SfxKind.StepHard,
                    1 => SfxKind.StepGrass,
                    _ => SfxKind.StepDirt,
                };
                if (footMode == 0 && footSurface != 3 && (_footStepParity & 1) == 0)
                    stepKind = SfxKind.ClothStealth;

                PlayWorld(stepKind, footPos, 95.0f, stateDb + massDb, 0.09f, basePitch);

                // Layered armor/gear clink for larger infantry formations marching briskly
                if (footCount >= 14 && footMode >= 1 && footSurface != 3)
                {
                    int armorEvery = footMode >= 2 ? 2 : 3;
                    if (_footStepParity % armorEvery == 0)
                        PlayWorld(SfxKind.ArmorMarch, footPos, 82.0f, (footMode == 3 ? -12.5f : -15.5f) + massDb * 0.5f, 0.10f, basePitch);
                }
            }
        }
        else
        {
            _footStepTimer = MathF.Min(_footStepTimer, 0.08f);
        }

        // 2. Cavalry multi-state hoof cadence (trot / canter / thunderous charge)
        if (cavCount > 0)
        {
            _cavStepTimer -= dt;
            if (_cavStepTimer <= 0.0f)
            {
                float cadence = cavMode switch
                {
                    0 => 0.78f, // Stealth walk
                    2 => 0.42f, // Force March canter
                    3 => 0.30f, // Sprint / Charge gallop
                    _ => 0.58f, // Normal trot
                };
                _cavStepTimer = cadence * (0.94f + (float)_rng.NextDouble() * 0.12f);

                float massDb = Math.Clamp(MathF.Log2(MathF.Max(1.0f, cavCount)) * 0.85f, 0.0f, 4.5f);
                float stateDb = cavMode switch { 0 => -16.5f, 2 => -8.0f, 3 => -5.5f, _ => -10.8f };
                float basePitch = cavMode switch { 0 => 0.78f, 2 => 1.12f, 3 => 1.32f, _ => 0.92f };

                if (cavWater)
                {
                    PlayWorld(SfxKind.WaterSplash, cavPos, 110.0f, stateDb + massDb + 1.5f, 0.10f, basePitch);
                }
                else
                {
                    PlayWorld(SfxKind.CavalryHooves, cavPos, 120.0f, stateDb + massDb + 1.5f, 0.06f, basePitch);
                }
            }
        }
        else
        {
            _cavStepTimer = MathF.Min(_cavStepTimer, 0.10f);
        }
    }

    public void PlayUi(SfxKind kind, float gainDb = 0.0f, float pitchJitter = 0.03f, float basePitch = 1.0f)
    {
        PlayFromBank(kind, isWorld: false, gainDb, pitchJitter, basePitch);
    }

    public void PlayWorld(SfxKind kind, Vector2 worldPosM, float maxHearingM = 125.0f, float gainDb = 0.0f, float pitchJitter = 0.09f, float basePitch = 1.0f)
    {
        if (Muted || !_initialized) return;
        float dist = worldPosM.DistanceTo(_listenerCenterM);
        float zoomReach = maxHearingM / Math.Clamp(_listenerZoom, 0.35f, 1.4f);
        if (dist > zoomReach) return;

        float ratio = Math.Clamp(dist / zoomReach, 0.0f, 1.0f);
        float attenDb = -22.0f * ratio * ratio;
        PlayFromBank(kind, isWorld: true, gainDb + attenDb, pitchJitter, basePitch);
    }

    public void PlayGateToggle(Vector2 worldPosM, bool opened)
    {
        PlayWorld(opened ? SfxKind.GateOpen : SfxKind.GateClose, worldPosM, 145.0f, -2.5f, 0.05f);
    }

    public void PlayOrderKey(string key, Vector2 worldPosM)
    {
        switch (key)
        {
            case "attack":
                PlayUi(SfxKind.OrderAttack, -4.5f, 0.05f);
                break;
            case "sprint":
                PlayUi(SfxKind.OrderSprint, -4.0f, 0.03f);
                break;
            case "force_march":
                PlayUi(SfxKind.OrderForceMarch, -4.5f, 0.03f);
                break;
            case "camp":
                PlayUi(SfxKind.OrderCamp, -6.5f, 0.04f);
                break;
            case "ui":
                PlayUi(SfxKind.UiClick, -10.5f, 0.04f);
                break;
            default:
                PlayUi(SfxKind.OrderMove, -5.0f, 0.04f);
                break;
        }
    }

    public void OnCombatImpact(BattleWorld world, int targetSid, int flags)
    {
        if (Muted || !_initialized || world == null) return;
        var k = world.Kernel;
        if ((uint)targetSid >= (uint)k.SoldierCount) return;
        var pos = new Vector2(k.PosXArr[targetSid], k.PosYArr[targetSid]);
        if (world.FogOfWarEnabled && world.VisionSystem != null && world.VisionSystem.IsCommanderVisionOnly(world)
            && world.VisionSystem.SampleClarityWorld(pos) < 0.05f)
            return;
        if ((flags & (int)BattleWorld.MeleeImpact.Charge) != 0)
            PlayWorld(SfxKind.CavalryCharge, pos, 130.0f, -5.5f, 0.08f);
        else if ((flags & (int)BattleWorld.MeleeImpact.Shield) != 0)
            PlayWorld(SfxKind.ShieldBlock, pos, 95.0f, -8.5f, 0.12f);
        else
            PlayWorld(SfxKind.SwordClash, pos, 95.0f, -10.0f, 0.13f);
    }

    public void OnArrowEvent(Vector2 fromM, Vector2 toM)
    {
        if (Muted || !_initialized) return;
        PlayWorld(SfxKind.ArrowVolley, (fromM + toM) * 0.5f, 115.0f, -9.5f, 0.11f);
    }

    private void PlayFromBank(SfxKind kind, bool isWorld, float gainDb, float pitchJitter, float basePitch)
    {
        if (Muted || !_initialized) return;
        int idx = (int)kind;
        if ((uint)idx >= KindCount) return;
        var bank = _banks[idx];
        if (bank == null || bank.Length == 0) return;
        if (_wallTime - _lastPlayedAt[idx] < _cooldowns[idx]) return;
        _lastPlayedAt[idx] = _wallTime;

        // Round-robin with occasional skip so consecutive hits NEVER sound identical
        int sampleIdx = _roundRobin[idx] % bank.Length;
        _roundRobin[idx] = sampleIdx + 1 + (bank.Length > 2 && _rng.Next(3) == 0 ? 1 : 0);
        var stream = bank[sampleIdx];
        if (stream == null) return;

        var pool = isWorld ? _worldPool : _uiPool;
        ref int cursor = ref (isWorld ? ref _worldCursor : ref _uiCursor);

        AudioStreamPlayer voice = null;
        for (int i = 0; i < pool.Length; i++)
        {
            int vi = (cursor + i) % pool.Length;
            if (!pool[vi].Playing)
            {
                voice = pool[vi];
                cursor = (vi + 1) % pool.Length;
                break;
            }
        }
        voice ??= pool[cursor++ % pool.Length];

        voice.Stream = stream;
        voice.VolumeDb = MasterVolumeDb + gainDb;
        float jitter = pitchJitter > 0.0f ? (float)(_rng.NextDouble() * 2.0 - 1.0) * pitchJitter : 0.0f;
        voice.PitchScale = Math.Clamp(basePitch + jitter, 0.65f, 1.45f);
        voice.Play();
    }
}
