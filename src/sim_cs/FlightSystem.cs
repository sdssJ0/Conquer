using System;
using System.Collections.Generic;
using Godot;
using System.Runtime.InteropServices;

namespace Conquerer.Sim;

public sealed class FlightSystem
{
    public List<Projectile> Active { get; } = new();
    private readonly List<Projectile> _impacts = new();

    // Compact impact outputs for AdvanceAndResolve (eliminates GD per-projectile damage loops & re-uploads)
    public ReadOnlySpan<int> OutHitVictims => CollectionsMarshal.AsSpan(_hitVictims);
    public ReadOnlySpan<int> OutHitShooters => CollectionsMarshal.AsSpan(_hitShooters);
    public ReadOnlySpan<float> OutHitNewHp => CollectionsMarshal.AsSpan(_hitNewHp);
    public ReadOnlySpan<byte> OutHitFlags => CollectionsMarshal.AsSpan(_hitFlags); // bit0=died, bit1=bleedVfx
    public ReadOnlySpan<Vector2> OutHitDirs => CollectionsMarshal.AsSpan(_hitDirs);
    public ReadOnlySpan<Vector2> OutEnvPos => CollectionsMarshal.AsSpan(_envPos);
    public ReadOnlySpan<Vector2> OutEnvDir => CollectionsMarshal.AsSpan(_envDir);
    public ReadOnlySpan<byte> OutEnvShield => CollectionsMarshal.AsSpan(_envShield);
    public float OutBlueDmgDelta { get; private set; }
    public float OutRedDmgDelta { get; private set; }
    public int OutDeathCount { get; private set; }

    private readonly List<int> _hitVictims = new(64);
    private readonly List<int> _hitShooters = new(64);
    private readonly List<float> _hitNewHp = new(64);
    private readonly List<byte> _hitFlags = new(64);
    private readonly List<Vector2> _hitDirs = new(64);
    private readonly List<int> _deadIds = new(32);
    private readonly List<Vector2> _envPos = new(64);
    private readonly List<Vector2> _envDir = new(64);
    private readonly List<byte> _envShield = new(64);

    public void Reset()
    {
        Active.Clear();
        _hitVictims.Clear(); _hitShooters.Clear(); _hitNewHp.Clear(); _hitFlags.Clear(); _hitDirs.Clear();
        _envPos.Clear(); _envDir.Clear(); _envShield.Clear(); _deadIds.Clear();
        OutDeathCount = 0;
        OutBlueDmgDelta = OutRedDmgDelta = 0;
        _impacts.Clear();
    }

    public void Spawn(Vector2 start, Vector2 target, Vector2 velocity, int faction,
        int shooter, long handle, double damage, double duration)
    {
        Active.Add(new Projectile {
            pos = start, start_pos = start, target_pos = target, vel = velocity,
            faction = faction, shooter_id = shooter, shooter_handle = handle,
            damage = damage, flight_time = duration
        });
    }

    // Stable compaction. All queries see the same post-melee snapshot.
    public List<Projectile> Advance(SimKernel kernel, double dt, float radius)
    {
        _impacts.Clear();
        int write = 0, count = Active.Count;
        for (int i = 0; i < count; i++)
        {
            var p = Active[i];
            if (!p.active) continue;
            p.elapsed += dt;
            if (p.elapsed < p.flight_time)
            {
                p.pos += p.vel * (float)dt;
                Active[write] = p;
                ++write;
                continue;
            }
            p.pos = p.target_pos;
            p.active = false;
            p.hit_id = kernel.QueryProjectileHit(p.target_pos, radius, p.faction);
            _impacts.Add(p);
        }
        if (write != count) Active.RemoveRange(write, count - write);
        return _impacts;
    }

    /// <summary>
    /// Advances all projectiles, queries hits against the shared post-melee snapshot, applies damage &amp; deaths
    /// directly inside C# SimKernel, and invalidates dead spatial-hash slots at batch end.
    /// </summary>
    public int AdvanceAndResolve(SimKernel kernel, double dt, float radius, float simTime, bool captureEnv, bool captureBleed)
    {
        _hitVictims.Clear();
        _hitShooters.Clear();
        _hitNewHp.Clear();
        _hitFlags.Clear();
        _hitDirs.Clear();
        _deadIds.Clear();
        _envPos.Clear();
        _envDir.Clear();
        _envShield.Clear();
        OutBlueDmgDelta = 0f;
        OutRedDmgDelta = 0f;
        OutDeathCount = 0;

        Advance(kernel, dt, radius);

        // Phase 2: Resolve all impacts and deaths after every hit query in this tick has completed.
        int impCount = _impacts.Count;
        for (int i = 0; i < impCount; i++)
        {
            var p = _impacts[i];
            int hitId = p.hit_id;
            Vector2 dir = p.vel.Normalized();
            bool shield = false;
            if (hitId >= 0)
            {
                float newHp = kernel.ApplyProjectileDamageInternal(
                    p.shooter_id, p.shooter_handle, hitId, (float)p.damage, simTime,
                    out float actual, out bool died, out int validShooter, out float victimMaxHp,
                    out byte victimFaction, out shield, dir);
                if (actual > 0f)
                {
                    if (victimFaction == 0) OutBlueDmgDelta += actual;
                    else OutRedDmgDelta += actual;
                    bool wantBleed = captureBleed && (died || actual >= victimMaxHp * 0.30f);
                    _hitVictims.Add(hitId);
                    _hitShooters.Add(validShooter);
                    _hitNewHp.Add(newHp);
                    _hitFlags.Add((byte)((died ? 1 : 0) | (wantBleed ? 2 : 0)));
                    _hitDirs.Add(p.vel);
                    if (died) _deadIds.Add(hitId);
                }
            }
            if (captureEnv)
            {
                _envPos.Add(p.target_pos);
                _envDir.Add(dir);
                _envShield.Add(shield ? (byte)1 : (byte)0);
            }
        }

        if (_deadIds.Count > 0)
        {
            OutDeathCount = _deadIds.Count;
            kernel.InvalidateSpatialHashIds(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_deadIds));
        }

        return _hitVictims.Count;
    }
}
