using Godot;
using System;
using System.Collections.Generic;

namespace Conquerer.Sim;

public partial class SimKernel
{
    // Vector lanes are multipliers for melee, ranged, charge damage and attack rate.
    // Stat changes are rare. Only the final product is read by combat workers.
    private Vector4[] _combatScale = Array.Empty<Vector4>();
    private readonly Dictionary<long, Effects> _effects = new();
    private readonly List<long> _expiredEffects = new();
    private readonly List<string> _expiredSources = new();
    private double _nextExpiry = double.PositiveInfinity;
    public Vector2[] OutShotScales { get; private set; } = Array.Empty<Vector2>();

    private sealed class Effects
    {
        public Vector4 Training = Vector4.One;
        public readonly SortedDictionary<string, (Vector4 Scale, double Until)> Timed =
            new(StringComparer.Ordinal);
        public double Next = double.PositiveInfinity;
    }

    private static bool ValidScale(Vector4 factor) => factor.IsFinite() &&
        factor.X >= 0 && factor.Y >= 0 && factor.Z >= 0 && factor.W > 0;

    private bool CanModify(long handle) => IsCurrentSoldier(handle) && _alive[(int)handle] != 0;

    private Effects ForSoldier(long handle)
    {
        if (!_effects.TryGetValue(handle, out var effects))
            _effects.Add(handle, effects = new Effects());
        return effects;
    }

    private void Resolve(long handle, Effects effects)
    {
        Vector4 result = effects.Training;
        effects.Next = double.PositiveInfinity;
        foreach (var value in effects.Timed.Values)
        {
            result *= value.Scale;
            effects.Next = Math.Min(effects.Next, value.Until);
        }
        _nextExpiry = Math.Min(_nextExpiry, effects.Next);
        _combatScale[(int)handle] = result;
    }

    public bool SetTrainingScale(long handle, Vector4 scale)
    {
        if (!CanModify(handle) || !ValidScale(scale)) return false;
        var effects = ForSoldier(handle);
        effects.Training = scale;
        Resolve(handle, effects);
        if (effects.Timed.Count == 0 && effects.Training == Vector4.One) _effects.Remove(handle);
        return true;
    }

    // Reapplying a source refreshes it. Expiry uses simulation seconds, not real time.
    public bool SetTimedScale(long handle, string source, Vector4 scale, double until)
    {
        if (!CanModify(handle) || string.IsNullOrWhiteSpace(source) ||
            !ValidScale(scale) || !double.IsFinite(until)) return false;
        var effects = ForSoldier(handle);
        effects.Timed[source] = (scale, until);
        Resolve(handle, effects);
        return true;
    }

    public bool HasTimedScale(long handle, string source, double now) =>
        _effects.TryGetValue(handle, out var effects) &&
        effects.Timed.TryGetValue(source, out var effect) && effect.Until > now;

    public bool RemoveTimedScale(long handle, string source)
    {
        if (!CanModify(handle) || !_effects.TryGetValue(handle, out var effects) ||
            !effects.Timed.Remove(source)) return false;
        Resolve(handle, effects);
        if (effects.Timed.Count == 0 && effects.Training == Vector4.One) _effects.Remove(handle);
        return true;
    }

    public Vector4 CombatScale(long handle) => CanModify(handle) ? _combatScale[(int)handle] : Vector4.Zero;

    private void ExpireEffects(double now)
    {
        // Upgrading a whole army must not introduce a per-tick scan of veterans.
        if (now < _nextExpiry) return;
        _nextExpiry = double.PositiveInfinity;
        foreach (var (handle, effects) in _effects)
        {
            if (!CanModify(handle))
            {
                _expiredEffects.Add(handle);
                continue;
            }
            if (effects.Next > now)
            {
                _nextExpiry = Math.Min(_nextExpiry, effects.Next);
                continue;
            }
            _expiredSources.Clear();
            foreach (var (source, value) in effects.Timed)
                if (value.Until <= now) _expiredSources.Add(source);
            foreach (string key in _expiredSources) effects.Timed.Remove(key);
            Resolve(handle, effects);
            if (effects.Timed.Count == 0 && effects.Training == Vector4.One)
                _expiredEffects.Add(handle);
        }
        foreach (long handle in _expiredEffects) _effects.Remove(handle);
        _expiredEffects.Clear();
    }

    private void PublishShotScales()
    {
        int count = OutRangedReadyIds.Length / 2;
        if (OutShotScales.Length != count)
            OutShotScales = count == 0 ? Array.Empty<Vector2>() : new Vector2[count];
        for (int j = 0; j < count; j++)
        {
            int id = OutRangedReadyIds[j * 2];
            OutShotScales[j] = new(_combatScale[id].Y, _combatScale[id].W);
        }
    }
}
