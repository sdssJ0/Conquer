namespace Conquerer.Sim;

/// Coalesce a volley or a group of promotions before presenting it. No references
/// to soldiers survive the simulation tick, including while a squad is unloaded.
public sealed class BattleFeedback
{
    public enum Kind { LostContact, Warcry, Elite, Veteran, Suppression }
    public readonly record struct Notice(Kind Type, int Count, int Tick);
    private readonly int[] _count = new int[5], _since = new int[5];
    public int Generation { get; private set; }

    public void Reset()
    {
        System.Array.Clear(_count);
        Generation++;
    }

    public void Add(Kind kind, int tick, int count = 1)
    {
        if (count <= 0) return;
        int index = (int)kind;
        if (_count[index] == 0) _since[index] = tick;
        _count[index] += count;
    }

    public bool TryTake(int tick, out Notice notice)
    {
        notice = default;
        for (int i = 0; i < _count.Length; ++i)
        {
            if (_count[i] == 0) continue;
            int age = tick - _since[i];
            if (age > 90) { _count[i] = 0; continue; }
            if (age < 12 && i >= (int)Kind.Elite) continue;
            notice = new Notice((Kind)i, _count[i], _since[i]);
            _count[i] = 0;
            return true;
        }
        return false;
    }
}
