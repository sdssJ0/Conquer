using System;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Pure simulation Day/Night &amp; 4-Season clock (zero Node/render dependencies).
/// 1 full in-game day = 180 s (3 real-time minutes at 1x speed).
/// 1 season = 3 in-game days (1 year = 12 days).
/// </summary>
public sealed class WorldClock
{
    public enum Season
    {
        Spring = 0,
        Summer = 1,
        Autumn = 2,
        Winter = 3,
    }

    public enum Weather
    {
        Clear = 0,
        Rain = 1,
        Fog = 2,
    }

    public readonly record struct VisualState(
        Color PlainWet,
        Color PlainMeadow,
        Color PlainWarm,
        float Snow,
        float Autumn,
        float TreeSnow,
        Color TreeTint,
        Color WaterTint,
        Color AtmoTint,
        Color AtmoShadow,
        Color WorldMod,
        float NightFactor,
        Vector3 LightDir);

    private readonly record struct SeasonPalette(
        Color PlainWet,
        Color PlainMeadow,
        Color PlainWarm,
        float Snow,
        float Autumn,
        float TreeSnow,
        Color TreeTint,
        Color WaterTint);

    public const float DayDurationSec = 180.0f;
    public const int DaysPerSeason = 3;
    public static readonly string[] SeasonNames = { "春", "夏", "秋", "冬" };
    public static readonly string[] PhaseNames = { "晨", "昼", "暮", "夜" };
    public static readonly string[] WeatherNames = { "晴", "雨", "雾" };
    public static readonly float[] PhaseTimes = { 0.27f, 0.48f, 0.74f, 0.04f }; // 06:30, 11:30, 17:45, 01:00

    public float TimeOfDay { get; set; } = 0.42f;
    public int DayIndex { get; set; } = 0;
    public float SeasonProgress { get; set; } = 0.25f;
    public int WeatherState { get; set; } = (int)Weather.Clear;
    public bool AutoAdvance { get; set; } = true;
    public int Version { get; set; } = 1;

    public WorldClock()
    {
        Reset();
    }

    public void Reset()
    {
        TimeOfDay = 0.42f;
        DayIndex = 0;
        SeasonProgress = 0.25f;
        WeatherState = (int)Weather.Clear;
        Version += 1;
    }

    public void reset() => Reset();

    public void Step(float dt)
    {
        if (!AutoAdvance || dt <= 0.0f)
            return;
        int prevDay = DayIndex;
        TimeOfDay += dt / DayDurationSec;
        while (TimeOfDay >= 1.0f)
        {
            TimeOfDay -= 1.0f;
            DayIndex += 1;
        }
        float totalDays = DayIndex + TimeOfDay;
        SeasonProgress = Mathf.PosMod(totalDays / DaysPerSeason, 4.0f);
        if (prevDay != DayIndex || dt > 0.0f)
            Version += 1;
    }

    public void step(float dt) => Step(dt);

    public int GetSeasonIndex() => ((int)MathF.Floor(Mathf.PosMod(SeasonProgress, 4.0f))) % 4;
    public int get_season_index() => GetSeasonIndex();

    public string GetSeasonName() => SeasonNames[GetSeasonIndex()];
    public string get_season_name() => GetSeasonName();

    public int GetPhaseIndex()
    {
        if (TimeOfDay >= 0.21f && TimeOfDay < 0.34f) return 0; // 晨
        if (TimeOfDay >= 0.34f && TimeOfDay < 0.67f) return 1; // 昼
        if (TimeOfDay >= 0.67f && TimeOfDay < 0.81f) return 2; // 暮
        return 3; // 夜
    }

    public int get_phase_index() => GetPhaseIndex();

    public string GetPhaseName() => PhaseNames[GetPhaseIndex()];
    public string get_phase_name() => GetPhaseName();

    public string GetWeatherName() => WeatherNames[Mathf.PosMod(WeatherState, WeatherNames.Length)];
    public string get_weather_name() => GetWeatherName();

    public string GetClockString()
    {
        int totalMin = (int)MathF.Floor(Mathf.PosMod(TimeOfDay, 1.0f) * 24.0f * 60.0f);
        int hh = (totalMin / 60) % 24;
        int mm = totalMin % 60;
        return $"{GetSeasonName()} · {hh:D2}:{mm:D2} {GetPhaseName()} · {GetWeatherName()}";
    }

    public string get_clock_string() => GetClockString();

    public void SetWeather(int w)
    {
        WeatherState = Mathf.PosMod(w, WeatherNames.Length);
        Version += 1;
    }

    public void set_weather(int w) => SetWeather(w);

    public void CycleWeather() => SetWeather((WeatherState + 1) % WeatherNames.Length);
    public void cycle_weather() => CycleWeather();

    public void SetSeason(int seasonIdx)
    {
        int s = Mathf.PosMod(seasonIdx, 4);
        DayIndex = s * DaysPerSeason;
        SeasonProgress = s + 0.25f;
        Version += 1;
    }

    public void set_season(int seasonIdx) => SetSeason(seasonIdx);

    public void CycleSeason() => SetSeason((GetSeasonIndex() + 1) % 4);
    public void cycle_season() => CycleSeason();

    public void SetTimeOfDay(float t)
    {
        TimeOfDay = Mathf.PosMod(t, 1.0f);
        int sIdx = GetSeasonIndex();
        int dayInSeason = DayIndex % DaysPerSeason;
        SeasonProgress = Mathf.PosMod((sIdx * DaysPerSeason + dayInSeason + TimeOfDay) / DaysPerSeason, 4.0f);
        Version += 1;
    }

    public void set_time_of_day(float t) => SetTimeOfDay(t);

    public void CycleTimePhase()
    {
        int nextPhase = (GetPhaseIndex() + 1) % PhaseTimes.Length;
        SetTimeOfDay(PhaseTimes[nextPhase]);
    }

    public void cycle_time_phase() => CycleTimePhase();

    public bool IsNight() => GetPhaseIndex() == 3;
    public bool is_night() => IsNight();

    public float GetNightFactor()
    {
        float dNoon = MathF.Abs(TimeOfDay - 0.5f) * 2.0f;
        return Mathf.SmoothStep(0.46f, 0.72f, dNoon);
    }

    public float get_night_factor() => GetNightFactor();

    public float GetSnowFactor()
    {
        float sp = Mathf.PosMod(SeasonProgress, 4.0f);
        int s0 = ((int)MathF.Floor(sp)) % 4;
        int s1 = (s0 + 1) % 4;
        float blendT = Mathf.SmoothStep(0.82f, 1.0f, sp - s0);
        float v0 = s0 == (int)Season.Winter ? 1.0f : 0.0f;
        float v1 = s1 == (int)Season.Winter ? 1.0f : 0.0f;
        return Mathf.Lerp(v0, v1, blendT);
    }

    public float get_snow_factor() => GetSnowFactor();

    public float GetAutumnFactor()
    {
        float sp = Mathf.PosMod(SeasonProgress, 4.0f);
        int s0 = ((int)MathF.Floor(sp)) % 4;
        int s1 = (s0 + 1) % 4;
        float blendT = Mathf.SmoothStep(0.82f, 1.0f, sp - s0);
        float v0 = s0 == (int)Season.Autumn ? 1.0f : 0.0f;
        float v1 = s1 == (int)Season.Autumn ? 1.0f : 0.0f;
        return Mathf.Lerp(v0, v1, blendT);
    }

    public float get_autumn_factor() => GetAutumnFactor();

    public bool IsRiverFrozen() => GetSnowFactor() >= 0.55f;
    public bool is_river_frozen() => IsRiverFrozen();

    public float GetVisionMultiplier()
    {
        float mult = Mathf.Lerp(1.0f, 0.58f, GetNightFactor());
        if (WeatherState == (int)Weather.Fog)
            mult *= 0.70f;
        else if (WeatherState == (int)Weather.Rain)
            mult *= 0.88f;
        return Math.Clamp(mult, 0.42f, 1.0f);
    }

    public float get_vision_multiplier() => GetVisionMultiplier();

    public float GetSpeedMultiplier()
    {
        float mult = Mathf.Lerp(1.0f, 0.84f, GetSnowFactor());
        if (WeatherState == (int)Weather.Rain)
            mult *= 0.94f;
        return mult;
    }

    public float get_speed_multiplier() => GetSpeedMultiplier();

    private static SeasonPalette GetSeasonPalette(int idx) => (idx % 4) switch
    {
        (int)Season.Spring => new SeasonPalette(
            new Color(0.737f, 0.788f, 0.600f),
            new Color(0.851f, 0.851f, 0.663f),
            new Color(0.922f, 0.831f, 0.600f),
            0.0f, 0.0f, 0.0f,
            new Color(1.02f, 1.03f, 0.96f),
            new Color(1.00f, 1.00f, 1.00f)),
        (int)Season.Summer => new SeasonPalette(
            new Color(0.585f, 0.705f, 0.475f),
            new Color(0.735f, 0.795f, 0.535f),
            new Color(0.895f, 0.795f, 0.515f),
            0.0f, 0.0f, 0.0f,
            new Color(0.85f, 0.98f, 0.80f),
            new Color(0.92f, 1.04f, 1.06f)),
        (int)Season.Autumn => new SeasonPalette(
            new Color(0.695f, 0.650f, 0.475f),
            new Color(0.825f, 0.725f, 0.505f),
            new Color(0.835f, 0.655f, 0.435f),
            0.0f, 1.0f, 0.0f,
            new Color(0.94f, 0.82f, 0.64f),
            new Color(0.88f, 0.91f, 0.96f)),
        _ => new SeasonPalette(
            new Color(0.785f, 0.820f, 0.835f),
            new Color(0.885f, 0.905f, 0.918f),
            new Color(0.920f, 0.925f, 0.935f),
            1.0f, 0.0f, 0.82f,
            new Color(0.84f, 0.90f, 0.95f),
            new Color(0.80f, 0.90f, 1.06f)),
    };

    public VisualState SampleVisualState()
    {
        float sp = Mathf.PosMod(SeasonProgress, 4.0f);
        int s0 = ((int)MathF.Floor(sp)) % 4;
        int s1 = (s0 + 1) % 4;
        float frac = sp - s0;
        float blendT = Mathf.SmoothStep(0.82f, 1.0f, frac);
        var p0 = GetSeasonPalette(s0);
        var p1 = GetSeasonPalette(s1);

        var plainWet = p0.PlainWet.Lerp(p1.PlainWet, blendT);
        var plainMeadow = p0.PlainMeadow.Lerp(p1.PlainMeadow, blendT);
        var plainWarm = p0.PlainWarm.Lerp(p1.PlainWarm, blendT);
        float snow = Mathf.Lerp(p0.Snow, p1.Snow, blendT);
        float autumn = Mathf.Lerp(p0.Autumn, p1.Autumn, blendT);
        float treeSnow = Mathf.Lerp(p0.TreeSnow, p1.TreeSnow, blendT);
        var treeTint = p0.TreeTint.Lerp(p1.TreeTint, blendT);
        var waterTint = p0.WaterTint.Lerp(p1.WaterTint, blendT);

        float t = Mathf.PosMod(TimeOfDay, 1.0f);
        float dawnW = MathF.Exp(-MathF.Pow((t - 0.27f) / 0.075f, 2.0f));
        float duskW = MathF.Exp(-MathF.Pow((t - 0.74f) / 0.080f, 2.0f));
        float nightF = GetNightFactor();

        var atmoTint = Colors.White;
        var atmoShadow = Colors.White;
        var worldMod = Colors.White;

        atmoTint = atmoTint.Lerp(new Color(1.06f, 0.91f, 0.82f), dawnW * 0.78f);
        atmoShadow = atmoShadow.Lerp(new Color(0.80f, 0.78f, 0.90f), dawnW * 0.72f);
        worldMod = worldMod.Lerp(new Color(0.98f, 0.90f, 0.84f), dawnW * 0.65f);

        atmoTint = atmoTint.Lerp(new Color(1.09f, 0.82f, 0.62f), duskW * 0.64f);
        atmoShadow = atmoShadow.Lerp(new Color(0.68f, 0.60f, 0.76f), duskW * 0.61f);
        worldMod = worldMod.Lerp(new Color(0.95f, 0.80f, 0.68f), duskW * 0.75f);

        atmoTint = atmoTint.Lerp(new Color(0.50f, 0.60f, 0.80f), nightF * 0.92f);
        atmoShadow = atmoShadow.Lerp(new Color(0.32f, 0.39f, 0.58f), nightF * 0.95f);
        worldMod = worldMod.Lerp(new Color(0.56f, 0.64f, 0.82f), nightF * 0.92f);

        if (WeatherState == (int)Weather.Rain)
        {
            atmoTint = atmoTint.Lerp(new Color(0.76f, 0.82f, 0.88f), 0.42f);
            atmoShadow = atmoShadow.Lerp(new Color(0.62f, 0.68f, 0.78f), 0.48f);
            worldMod = worldMod.Lerp(new Color(0.82f, 0.86f, 0.91f), 0.38f);
        }
        else if (WeatherState == (int)Weather.Fog)
        {
            atmoTint = atmoTint.Lerp(new Color(0.88f, 0.90f, 0.91f), 0.36f);
            atmoShadow = atmoShadow.Lerp(new Color(0.78f, 0.81f, 0.84f), 0.44f);
            worldMod = worldMod.Lerp(new Color(0.88f, 0.90f, 0.92f), 0.28f);
        }

        float dayU = Math.Clamp((t - 0.22f) / 0.56f, 0.0f, 1.0f);
        float sunX = Mathf.Lerp(-0.78f, 0.68f, dayU);
        float sunY = -0.65f + 0.22f * MathF.Abs(dayU * 2.0f - 1.0f);
        float sunZ = Mathf.Lerp(0.38f, 0.54f, MathF.Sin(dayU * MathF.PI));
        var dayLight = new Vector3(sunX, sunY, sunZ).Normalized();
        var moonLight = new Vector3(-0.48f, -0.58f, 0.65f).Normalized();
        var lightDir = dayLight.Lerp(moonLight, nightF).Normalized();

        return new VisualState(
            plainWet, plainMeadow, plainWarm,
            snow, autumn, treeSnow,
            treeTint, waterTint,
            atmoTint, atmoShadow, worldMod,
            nightF, lightDir);
    }

    public Godot.Collections.Dictionary sample_visual_state()
    {
        var s = SampleVisualState();
        return new Godot.Collections.Dictionary
        {
            ["plain_wet"] = s.PlainWet,
            ["plain_meadow"] = s.PlainMeadow,
            ["plain_warm"] = s.PlainWarm,
            ["snow"] = s.Snow,
            ["autumn"] = s.Autumn,
            ["tree_snow"] = s.TreeSnow,
            ["tree_tint"] = s.TreeTint,
            ["water_tint"] = s.WaterTint,
            ["atmo_tint"] = s.AtmoTint,
            ["atmo_shadow"] = s.AtmoShadow,
            ["world_mod"] = s.WorldMod,
            ["night_factor"] = s.NightFactor,
            ["light_dir"] = s.LightDir,
        };
    }
}
