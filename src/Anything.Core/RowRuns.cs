namespace Anything.Core;

/// <summary>Rows next to each other in a list, both ends included.</summary>
public readonly record struct RowRun(int From, int To)
{
    public int Count => To - From + 1;
}

/// <summary>
/// The selected rows of a long list as runs of neighbours, in order and with a gap between any two: a million rows
/// selected with Shift are one run. A list can select one range in one go, however long, but every other row takes a
/// message of its own (about 10 µs with all it sets off), so how to select many rows is worked out here first.
/// </summary>
public static class RowRuns
{
    /// <summary>How many rows they are.</summary>
    public static int Count(IReadOnlyList<RowRun> runs)
    {
        int rows = 0;
        foreach (var run in runs) rows += run.Count;
        return rows;
    }

    /// <summary>The same rows and those of <paramref name="more"/>.</summary>
    public static List<RowRun> Add(IReadOnlyList<RowRun> runs, RowRun more)
    {
        var all = new List<RowRun>(runs.Count + 1);
        bool added = false;
        foreach (var run in runs)
        {
            if (run.To < more.From - 1) all.Add(run);
            else if (run.From > more.To + 1)
            {
                if (!added) all.Add(more);
                added = true;
                all.Add(run);
            }
            else more = new RowRun(Math.Min(run.From, more.From), Math.Max(run.To, more.To)); // touching: one run
        }
        if (!added) all.Add(more);
        return all;
    }

    /// <summary>The other rows of a list of <paramref name="count"/>.</summary>
    public static List<RowRun> Others(IReadOnlyList<RowRun> runs, int count)
    {
        var others = new List<RowRun>(runs.Count + 1);
        int next = 0;
        foreach (var run in runs)
        {
            if (run.From > next) others.Add(new RowRun(next, run.From - 1));
            next = run.To + 1;
        }
        if (next < count) others.Add(new RowRun(next, count - 1));
        return others;
    }

    /// <summary>The rows that show one of <paramref name="wanted"/>, in a list showing <paramref name="shown"/> (index ids, 0 and up).</summary>
    public static List<RowRun> Showing(ReadOnlySpan<int> wanted, ReadOnlySpan<int> shown)
    {
        var runs = new List<RowRun>();
        int max = -1;
        foreach (int id in wanted) max = Math.Max(max, id);
        if (max < 0) return runs;
        var bits = new ulong[(max >> 6) + 1];
        foreach (int id in wanted)
            if (id >= 0) bits[id >> 6] |= 1UL << (id & 63);
        int from = -1;
        for (int row = 0; row < shown.Length; row++)
        {
            int id = shown[row];
            bool selected = (uint)id <= (uint)max && (bits[id >> 6] >> (id & 63) & 1) != 0;
            if (selected == from >= 0) continue;
            if (!selected) runs.Add(new RowRun(from, row - 1));
            from = selected ? row : -1;
        }
        if (from >= 0) runs.Add(new RowRun(from, shown.Length - 1));
        return runs;
    }

    /// <summary>
    /// How to select exactly <paramref name="runs"/> with the fewest messages: the range to select in one go (null when
    /// there is nothing to select), and how many rows then still have to be changed one by one: those in its gaps
    /// taken out, and those outside it added.
    /// </summary>
    public static (RowRun? AtOnce, int Changes) Plan(IReadOnlyList<RowRun> runs)
    {
        // The stretch of neighbouring runs that saves the most: every row in it is saved, every row in a gap costs.
        RowRun? best = null;
        long bestSaved = 0, saved = 0, rows = 0;
        int from = 0;
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            long gap = i == 0 ? 0 : run.From - runs[i - 1].To - 1;
            if (saved - gap > 0) saved += run.Count - gap;
            else (saved, from) = (run.Count, run.From);
            if (saved > bestSaved) (bestSaved, best) = (saved, new RowRun(from, run.To));
            rows += run.Count;
        }
        return (best, (int)(rows - bestSaved));
    }

    /// <summary>The rows to change one by one once <paramref name="atOnce"/> (null: nothing) is all that is selected.</summary>
    public static IEnumerable<(int Row, bool Selected)> Changes(IReadOnlyList<RowRun> runs, RowRun? atOnce)
    {
        int next = atOnce?.From ?? 0; // the first row of the range not looked at yet
        foreach (var run in runs)
        {
            if (atOnce is { } range && run.From >= range.From && run.To <= range.To)
            {
                for (int row = next; row < run.From; row++) yield return (row, false);
                next = run.To + 1;
            }
            else
                for (int row = run.From; row <= run.To; row++) yield return (row, true);
        }
    }
}
