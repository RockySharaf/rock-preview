using Anything.Core;

namespace Anything.Tests;

/// <summary>The selected rows of a long list as runs, and the fewest messages that select them.</summary>
public class RowRunsTests
{
    static List<RowRun> Runs(params (int From, int To)[] runs) => runs.Select(r => new RowRun(r.From, r.To)).ToList();

    /// <summary>What a list ends up with when the plan is carried out: the range first, then row by row.</summary>
    static (List<int> Rows, int Messages) CarryOut(List<RowRun> runs, RowRun? atOnce)
    {
        var selected = new SortedSet<int>();
        if (atOnce is { } range) for (int i = range.From; i <= range.To; i++) selected.Add(i);
        int messages = 0;
        foreach (var (row, on) in RowRuns.Changes(runs, atOnce))
        {
            messages++;
            Assert.True(on ? selected.Add(row) : selected.Remove(row), $"row {row} was so already");
        }
        return (selected.ToList(), messages);
    }

    static List<int> Rows(IEnumerable<RowRun> runs) => runs.SelectMany(r => Enumerable.Range(r.From, r.Count)).ToList();

    [Fact]
    public void One_range_is_selected_in_one_go_however_long()
    {
        var plan = RowRuns.Plan(Runs((10, 900_000)));
        Assert.Equal(new RowRun(10, 900_000), plan.AtOnce);
        Assert.Equal(0, plan.Changes);
    }

    [Fact]
    public void All_but_a_few_rows_take_only_those_few_out()
    {
        var plan = RowRuns.Plan(Runs((0, 499_999), (500_001, 999_999)));
        Assert.Equal(new RowRun(0, 999_999), plan.AtOnce);
        Assert.Equal(1, plan.Changes);
    }

    [Fact]
    public void Rows_far_from_the_long_range_are_added_to_it()
    {
        var plan = RowRuns.Plan(Runs((3, 3), (1000, 50_000), (90_000, 90_001)));
        Assert.Equal(new RowRun(1000, 50_000), plan.AtOnce);
        Assert.Equal(3, plan.Changes);
    }

    [Fact]
    public void Nothing_selected_needs_nothing()
    {
        var plan = RowRuns.Plan([]);
        Assert.Null(plan.AtOnce);
        Assert.Equal(0, plan.Changes);
        Assert.Empty(RowRuns.Changes([], null));
    }

    [Fact]
    public void Every_plan_selects_exactly_the_rows_and_costs_what_it_says()
    {
        var random = new Random(7);
        for (int round = 0; round < 500; round++)
        {
            var runs = new List<RowRun>();
            for (int at = random.Next(4); at < 80; at += 2 + random.Next(12))
            {
                int to = Math.Min(79, at + random.Next(9));
                runs.Add(new RowRun(at, to));
                at = to;
            }
            var (atOnce, changes) = RowRuns.Plan(runs);
            var (rows, messages) = CarryOut(runs, atOnce);
            Assert.Equal(Rows(runs), rows);
            Assert.Equal(changes, messages);
            Assert.Equal(Rows(runs), CarryOut(runs, null).Rows); // without the range (it failed): row by row

            // No other range would have needed fewer.
            for (int from = 0; from < runs.Count; from++)
                for (int to = from; to < runs.Count; to++)
                    Assert.True(CarryOut(runs, new RowRun(runs[from].From, runs[to].To)).Messages >= changes);
        }
    }

    [Fact]
    public void The_other_rows_are_the_gaps_and_both_ends()
    {
        Assert.Equal(Runs((0, 1), (4, 6), (8, 9)), RowRuns.Others(Runs((2, 3), (7, 7)), 10));
        Assert.Equal(Runs((0, 9)), RowRuns.Others([], 10));
        Assert.Empty(RowRuns.Others(Runs((0, 9)), 10));
        Assert.Empty(RowRuns.Others([], 0));
        Assert.Equal(Runs((1, 8)), RowRuns.Others(Runs((0, 0), (9, 9)), 10));
    }

    [Fact]
    public void Rows_added_join_the_runs_they_touch()
    {
        var runs = Runs((2, 4), (10, 12), (20, 22));
        Assert.Equal(Runs((2, 4), (6, 7), (10, 12), (20, 22)), RowRuns.Add(runs, new RowRun(6, 7)));
        Assert.Equal(Runs((2, 12), (20, 22)), RowRuns.Add(runs, new RowRun(5, 9)));   // next to both
        Assert.Equal(Runs((0, 30)), RowRuns.Add(runs, new RowRun(0, 30)));
        Assert.Equal(Runs((0, 0), (2, 4), (10, 12), (20, 22)), RowRuns.Add(runs, new RowRun(0, 0)));
        Assert.Equal(Runs((2, 4), (10, 12), (20, 25)), RowRuns.Add(runs, new RowRun(21, 25)));
        Assert.Equal(Runs((2, 4), (10, 12), (20, 22), (30, 31)), RowRuns.Add(runs, new RowRun(30, 31)));
        Assert.Equal(Runs((5, 6)), RowRuns.Add([], new RowRun(5, 6)));
        Assert.Equal(runs, RowRuns.Add(runs, new RowRun(11, 11)));                     // there already
    }

    [Fact]
    public void Files_are_found_again_where_a_refresh_or_a_new_order_put_them()
    {
        int[] before = [5, 6, 7, 8, 9, 70, 200];
        int[] wanted = before[1..5]; // 6, 7, 8, 9
        // One file new among them, one gone: the same files stay selected, and the new one isn't.
        Assert.Equal(Runs((1, 2), (4, 4)), RowRuns.Showing(wanted, [5, 6, 7, 300, 9, 70, 200]));
        // The other way round.
        Assert.Equal(Runs((2, 5)), RowRuns.Showing(wanted, before.Reverse().ToArray()));
        Assert.Equal(Runs((0, 6)), RowRuns.Showing(before, before));
        Assert.Empty(RowRuns.Showing([], before));
        Assert.Empty(RowRuns.Showing([64, 1000], before));
        Assert.Empty(RowRuns.Showing([5], []));
    }
}
