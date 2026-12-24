using System;
using System.Threading.Tasks;

namespace Conquerer.Sim;

internal static class BattleRanges
{
    // Share the machine with the renderer and map generation. Avoid a partitioner
    // and one allocated range tuple per batch on every pass of every tick.
    private static readonly int MaxWorkers = Math.Clamp(Environment.ProcessorCount - 2, 1, 8);

    internal static void Run(int n, int threshold, Action<int, int> body)
    {
        int count = Math.Min(MaxWorkers, (n + 191) / 192);
        if (n < threshold || count <= 1)
        {
            body(0, n);
            return;
        }
        Parallel.For(0, count, i => body(i * n / count, (i + 1) * n / count));
    }
}
