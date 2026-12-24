using Godot;

namespace Conquerer.Sim;

// Snake-case names preserve the existing read API for game events and tests.
public struct Projectile
{
    public Projectile() { }
    public Vector2 pos { get; set; }
    public Vector2 start_pos { get; set; }
    public Vector2 target_pos { get; set; }
    public Vector2 vel { get; set; }
    public int faction { get; set; }
    public int shooter_id { get; set; } = -1;
    public long shooter_handle { get; set; }
    public double damage { get; set; }
    public double flight_time { get; set; } = 0.1;
    public double elapsed { get; set; }
    public bool active { get; set; } = true;
    public int hit_id { get; set; } = -1;
}
