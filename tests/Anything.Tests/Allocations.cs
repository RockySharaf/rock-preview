namespace Anything.Tests;

/// <summary>What code allocates on its thread, for tests that say it is nothing.</summary>
internal static class Allocations
{
    /// <summary>
    /// The least that the work allocates in one of some rounds. A single round can count about 8 KB that aren't the work's: when a
    /// garbage collection that other threads caused falls into it, or when the runtime compiles the work's loop anew meanwhile. What
    /// the work itself allocates, it does in every round.
    /// </summary>
    public static long Least(Action work, int rounds = 20)
    {
        long least = long.MaxValue;
        for (int i = 0; i < rounds && least > 0; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            work();
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return least;
    }
}
