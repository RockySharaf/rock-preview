using Anything.Core;
using Step = Anything.Core.MemoryRelease.ReleaseStep;

namespace Anything.Tests;

/// <summary>
/// <see cref="MemoryRelease"/>: the collection that stops every thread for a quarter of a second runs at once only with no
/// folder watched (a watched folder's change buffer overflows meanwhile) or with the watched folders quiet for 2 seconds
/// (a watched system drive is often quiet that long, never for 30); otherwise a background one now and another 5 seconds
/// later, while the full one waits for such a quiet spell, given up after 10 minutes of changes.
/// </summary>
public sealed class MemoryReleaseTests
{
    const long Now = 50_000_000;

    [Fact]
    public void With_no_folder_watched_the_full_collection_runs_at_once()
    {
        Assert.Equal(Step.Full, MemoryRelease.Decide(watchers: 0, Now, lastChange: Now, pendingSince: 0, settled: false));
        Assert.Equal(Step.Full, MemoryRelease.Decide(watchers: 0, Now, lastChange: Now, pendingSince: Now - 1000, settled: true)); // the watchers went away
    }

    [Fact]
    public void While_watched_folders_change_a_background_collection_runs_and_the_full_one_waits()
    {
        Assert.Equal(Step.Background, MemoryRelease.Decide(watchers: 2, Now, lastChange: Now - 1_000, pendingSince: 0, settled: false));
        // Already quiet for 2 seconds: no reason to wait.
        Assert.Equal(Step.Full, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 2_000, pendingSince: 0, settled: false));
    }

    [Fact]
    public void A_second_background_collection_runs_5_seconds_later_though_changes_keep_coming()
    {
        // The first frees the garbage inside the process; a second often hands much of it back to Windows meanwhile.
        Assert.Equal(Step.Wait, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 500, pendingSince: Now - 4_999, settled: false));
        Assert.Equal(Step.Background, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 500, pendingSince: Now - 5_000, settled: false));
        // Only one: then the full one waits for a quiet spell.
        Assert.Equal(Step.Wait, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 500, pendingSince: Now - 60_000, settled: true));
    }

    [Fact]
    public void The_full_collection_runs_once_the_watched_folders_are_quiet_for_2_seconds()
    {
        long since = Now - 40_000;
        Assert.Equal(Step.Wait, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 1_999, pendingSince: since, settled: true));
        Assert.Equal(Step.Full, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 2_000, pendingSince: since, settled: true));
        // Quiet before the second background one was due: the full one goes first, and that is all.
        Assert.Equal(Step.Full, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 3_000, pendingSince: Now - 1_000, settled: false));
    }

    [Fact]
    public void A_full_collection_still_waiting_after_10_minutes_of_changes_is_dropped()
    {
        Assert.Equal(Step.Wait, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 1_000, pendingSince: Now - 599_999, settled: true));
        Assert.Equal(Step.Drop, MemoryRelease.Decide(watchers: 1, Now, lastChange: Now - 1_000, pendingSince: Now - 600_000, settled: true));
    }

    [Fact]
    public void Each_look_comes_as_a_quiet_spell_from_the_last_change_would_reach_2_seconds()
    {
        // A watched C:\ was quiet for 2 seconds 7 times in a minute, for 3 only once: looked at on a fixed beat, most of
        // those spells would end between two looks (and with a 30-second rule every 5 seconds, it never ran).
        Assert.Equal(1_700, MemoryRelease.NextCheckMs(Now, lastChange: Now - 300, pendingSince: Now - 10_000, settled: true));
        // A change since the last look only moves the next one on; never sooner than the clock can tell.
        Assert.Equal(2_000, MemoryRelease.NextCheckMs(Now, lastChange: Now, pendingSince: Now - 10_000, settled: true));
        Assert.Equal(MemoryRelease.MinCheckMs, MemoryRelease.NextCheckMs(Now, lastChange: Now - 1_995, pendingSince: Now - 10_000, settled: true));
        // Sooner for the second background collection, and for giving up.
        Assert.Equal(300, MemoryRelease.NextCheckMs(Now, lastChange: Now, pendingSince: Now - 4_700, settled: false));
        Assert.Equal(500, MemoryRelease.NextCheckMs(Now, lastChange: Now, pendingSince: Now - 599_500, settled: true));
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Only_MemoryRelease_forces_the_full_collection_in_the_apps_process()
    {
        string core = Path.Combine(RepoRoot(), "src", "Anything.Core");
        var forcing = Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("GCCollectionMode.Aggressive", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(core, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        // The service runs in its own process, which watches no folders.
        Assert.Equal(["Indexing/VolumeService.cs", "MemoryRelease.cs"], forcing);
    }
}
