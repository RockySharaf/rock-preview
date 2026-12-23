using Anything.Core.Content;
using Anything.Core.Content.Indexing;

namespace Anything.Tests.Content.Indexing;

/// <summary>Files that change while they are being read, and files that come back before the commit that was to delete them.</summary>
public class LateChangesTests
{
    const string A = @"C:\Users\Me\a.txt", B = @"C:\Users\Me\b.txt", Busy = @"C:\Users\Me\busy.txt";

    /// <summary>A harness whose files are read on the reader's own thread, as in the app; one read can be held up.</summary>
    sealed class Reading : IDisposable
    {
        readonly ManualResetEventSlim _go = new(false);
        volatile bool _holdNext, _held;
        public readonly Harness H = new(options: new ContentIndexOptions { ThreadedReads = true });

        public Reading()
        {
            H.Folder(@"C:\Users\Me");
            H.File(A, "one");
            H.Files.OnRead = r =>
            {
                if (!_holdNext) return null;
                _holdNext = false;
                // What a read brings is the file it opened, whatever happens to the name meanwhile.
                var (size, modified, body, _) = H.Files.Get(r.FullPath);
                _held = true;
                _go.Wait(60_000);
                return new ContentRead(new ExtractedDoc { Kind = r.Kind, Status = DocStatus.Ok, Body = body, BytesRead = size, ElapsedMs = 1 }, size, modified, false, false);
            };
            H.Start();
            Pass(12);
            Assert.Equal("one", H.Doc(A)!.Body);
        }

        /// <summary>The next read waits for <see cref="Finish"/>: passes the time until it is under way.</summary>
        public void Hold(Action change)
        {
            _holdNext = true;
            change();
            Pass(6);
            Assert.True(_held, "nothing was read");
        }

        public void Finish()
        {
            _held = false;
            _go.Set();
            Run();
            _go.Reset();
        }

        /// <summary>Time passes; a read that isn't held ends in the second it began in.</summary>
        public void Pass(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                H.Clock.Advance(1000);
                Run();
            }
        }

        void Run() => Assert.True(SpinWait.SpinUntil(() => { H.Run(); return _held || H.Follower.InFlight == 0; }, 30_000), "a read never ended");

        public void Dispose()
        {
            _go.Set();
            H.Dispose();
        }
    }

    [Fact]
    public void A_file_replaced_while_it_is_read_is_read_again()
    {
        using var r = new Reading();
        r.Hold(() => r.H.Change(A, "two"));
        // Saved again as Word does it: a new file takes the name. Its turn comes while the first read still goes on.
        r.H.Delete(A);
        r.H.File(A, "three");
        r.Pass(7);
        r.Finish();
        r.Pass(12);
        Assert.Equal("three", r.H.Doc(A)!.Body);
        Assert.Equal(r.H.Id(A), r.H.BoundId(A));
        Assert.Single(r.H.Store.Live());
    }

    [Fact]
    public void A_file_saved_in_place_while_it_is_read_is_read_again()
    {
        using var r = new Reading();
        r.Hold(() => r.H.Change(A, "two"));
        r.H.Change(A, "three");
        r.Pass(2);
        r.Finish();
        r.Pass(12);
        Assert.Equal("two", r.H.Doc(A)!.Body); // a changed file is read at most once every 10 minutes
        r.H.Clock.Advance(600_000);
        r.Pass(12);
        Assert.Equal("three", r.H.Doc(A)!.Body);
        Assert.Equal(1, r.H.Content.Status.Total);
    }

    [Fact]
    public void A_new_file_replaced_during_its_first_read_is_read_and_counted_once()
    {
        using var r = new Reading();
        r.Hold(() => r.H.File(B, "first"));
        r.H.Change(B, "first, longer");
        r.Pass(1);
        r.H.Delete(B);
        r.H.File(B, "second");
        r.Pass(7);
        r.Finish();
        r.Pass(12);
        Assert.Equal("second", r.H.Doc(B)!.Body);
        Assert.Equal(2, r.H.Content.Status.Total);
        Assert.Equal(2, r.H.Content.Status.Done);
    }

    [Fact]
    public void A_file_saved_while_the_names_are_read_again_keeps_nothing_old()
    {
        using var r = new Reading();
        r.Hold(() => r.H.Change(A, "two"));
        // Rebuild Index: every name comes back under a new id, this one saved meanwhile.
        r.H.Index.Clear();
        r.H.ForgetIds();
        r.H.File(A, "three");
        r.Pass(3);
        r.Finish();
        r.H.Clock.Advance(600_000);
        r.Pass(12);
        Assert.Equal("three", r.H.Doc(A)!.Body);
        Assert.Equal(r.H.Id(A), r.H.BoundId(A));
    }

    [Fact]
    public void A_file_marked_not_to_be_indexed_while_it_is_read_leaves_no_words()
    {
        using var r = new Reading();
        r.Hold(() => r.H.Change(A, "two"));
        r.H.Index.Update(r.H.Id(A), attributes: (FileAttributes)0x2020);
        r.Pass(1);
        Assert.Equal((DocStatus.OptedOut, ""), (r.H.Row(A)!.Value.Status, r.H.Doc(A)!.Body)); // the words it had go at once
        r.Finish();
        r.Pass(12);
        Assert.Equal((DocStatus.OptedOut, ""), (r.H.Row(A)!.Value.Status, r.H.Doc(A)!.Body)); // and those just read never come
    }

    [Fact]
    public void Two_dropped_reads_within_ten_minutes_count_as_one()
    {
        var limiter = new RepeatLimiter();
        limiter.Dropped(1, 1000);
        Assert.Equal(0, limiter.NotBefore(1)); // replaced while it was read: read again at once
        limiter.Dropped(1, 60_000);
        Assert.Equal(60_000 + RepeatLimiter.IntervalMs, limiter.NotBefore(1)); // and again: in 10 minutes
        limiter.Dropped(2, 1000);
        limiter.Dropped(2, 1000 + RepeatLimiter.IntervalMs);
        Assert.Equal(0, limiter.NotBefore(2));
    }

    [Fact]
    public void A_file_in_use_that_is_replaced_before_its_next_try_is_read_then()
    {
        using var h = Ready();
        h.Files.OnRead = r => new ContentRead(ExtractedDoc.Failed(r.Kind, DocStatus.Ok), r.ExpectedSize, r.ExpectedModifiedUtc, Retry: true, false);
        h.Change(A, "two");
        h.Settle(); // in use: tried again in a minute
        h.Files.OnRead = null;
        h.Delete(A);
        h.File(A, "three");
        h.Settle();
        Assert.Equal("alpha", h.Doc(A)!.Body);
        h.Pass(61_000, step: 5000);
        Assert.Equal("three", h.Doc(A)!.Body);
        Assert.Equal(h.Id(A), h.BoundId(A));
    }

    static Harness Ready(Action<Harness>? files = null)
    {
        var h = new Harness();
        h.Folder(@"C:\Users\Me");
        h.File(A, "alpha");
        h.File(Busy, "log");
        files?.Invoke(h);
        h.Start();
        h.Settle();
        return h;
    }

    /// <summary>Time passes while another file keeps changing: what waits for the commit goes on waiting (up to 5 minutes).</summary>
    static void PassBusy(Harness h, int seconds)
    {
        int commits = h.Follower.Commits;
        for (int i = 0; i < seconds; i++)
        {
            h.Change(Busy, "log " + h.NextTime());
            h.Pass(1000);
        }
        Assert.Equal(commits, h.Follower.Commits);
    }

    [Fact]
    public void A_file_restored_before_the_commit_that_was_to_delete_it_keeps_its_words()
    {
        using var h = Ready();
        int reads = h.Files.Reads;
        h.Index.Remove(h.Id(A)); // deleted to the Recycle Bin
        PassBusy(h, 15);
        Assert.Equal(0, h.Follower.PendingDeletes); // its 10 s are over: the delete waits for the commit
        Assert.Equal(1, h.Content.Status.Total);
        h.Readd(A);
        PassBusy(h, 2);
        Assert.Equal(2, h.Content.Status.Total);
        Assert.Equal(reads, h.Files.Reads);
        h.Settle();
        Assert.Equal("alpha", h.Doc(A)!.Body);
        Assert.Equal(h.Id(A), h.BoundId(A));
        Assert.DoesNotContain(A, h.Files.ReadPaths[reads..]);
    }

    [Fact]
    public void A_file_moved_out_and_back_before_the_commit_keeps_its_words()
    {
        using var h = Ready();
        h.Rename(A, @"C:\Other\a.txt");
        PassBusy(h, 15);
        Assert.Equal(1, h.Content.Status.Total);
        h.Rename(@"C:\Other\a.txt", A);
        PassBusy(h, 2);
        Assert.Equal(2, h.Content.Status.Total);
        h.Settle();
        Assert.Equal("alpha", h.Doc(A)!.Body);
        Assert.Equal(h.Id(A), h.BoundId(A));
        Assert.Equal(1, h.Files.ReadPaths.Count(p => p == A));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_folder_moved_out_and_back_before_the_commit_keeps_its_words(bool edited)
    {
        const string Docs = @"C:\Users\Me\Docs", Away = @"C:\Other\Docs";
        using var h = Ready(h => { h.File(Docs + @"\one.txt", "first"); h.File(Docs + @"\two.txt", "second"); });
        h.Rename(Docs, Away);
        PassBusy(h, 15);
        Assert.Equal(2, h.Content.Status.Total);
        if (edited) h.Change(Away + @"\two.txt", "second, edited there");
        PassBusy(h, 1);
        h.Rename(Away, Docs);
        PassBusy(h, 1);
        Assert.Equal(4, h.Content.Status.Total);
        h.Settle();
        Assert.Equal("first", h.Doc(Docs + @"\one.txt")!.Body);
        Assert.Equal(edited ? "second, edited there" : "second", h.Doc(Docs + @"\two.txt")!.Body);
        Assert.Equal(h.Id(Docs + @"\one.txt"), h.BoundId(Docs + @"\one.txt"));
        Assert.Equal(1, h.Files.ReadPaths.Count(p => p == Docs + @"\one.txt"));
    }

    [Fact]
    public void A_copy_under_the_old_name_of_a_file_just_renamed_keeps_the_words()
    {
        using var h = Ready();
        var (size, modified, _, _) = h.Files.Get(A);
        h.Rename(A, B);
        PassBusy(h, 2);
        h.File(A, "alpha", size, modified); // copied back: Explorer keeps the date
        PassBusy(h, 2);
        h.Settle();
        Assert.Equal("alpha", h.Doc(A)!.Body);
        Assert.Equal("alpha", h.Doc(B)!.Body);
        Assert.Equal(h.Id(A), h.BoundId(A));
        Assert.Equal(h.Id(B), h.BoundId(B));
        Assert.Equal(3, h.Content.Status.Total);
    }
}
