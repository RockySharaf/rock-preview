using System.Reflection;
using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Content;
using Anything.Core.Content.Indexing;
using Anything.Core.Indexing;

namespace Anything.Tests.Content.Indexing;

/// <summary>
/// Files that can't be read now, because their share is off or their drive is being ejected: nothing else waits for them,
/// and the status says why they wait.
/// </summary>
public class HeldFilesTests
{
    const string Share = @"\\nas\jobs", A = Share + @"\a.txt", B = Share + @"\b.txt", Local = @"C:\Users\Me\local.txt";

    /// <summary>A local file and two on a share, read inside.</summary>
    static Harness WithShare(Action<Harness> before, ContentIndexOptions? options = null)
    {
        var s = Harness.DefaultSettings();
        s.ReadNetworkDrives = true;
        var h = new Harness(s, options: options);
        h.Folder(@"C:\Users\Me");
        h.File(Local, "local words");
        h.File(B, "second");
        h.File(A, "first");
        before(h);
        h.Start();
        h.Settle();
        return h;
    }

    static (ContentPhase, int, int, string?) Status(Harness h)
        => (h.Content.Status.Phase, h.Content.Status.Done, h.Content.Status.Total, h.Content.Status.Reason);

    [Fact]
    public void A_share_that_is_off_holds_nothing_else_up_and_the_status_says_so()
    {
        using var h = WithShare(h => h.Gate.Set(Share, RootStatus.Offline));
        Assert.Equal("local words", h.Doc(Local)!.Body);
        Assert.Equal((ContentPhase.Paused, 1, 3, @"a drive can't be reached (\\nas\jobs)"), Status(h));
        Assert.True(h.Store.ScrubCalls > 0, "the store is never checked while files wait");
        h.Change(Local, "edited");
        h.Pass(10_000); // seen within 2 s, left alone for 5, committed 2 s later
        Assert.Equal("edited", h.Doc(Local)!.Body);
        h.Gate.Set(Share, RootStatus.Ready);
        h.Settle();
        Assert.Equal(("first", "second"), (h.Doc(A)!.Body, h.Doc(B)!.Body));
        Assert.Equal((ContentPhase.UpToDate, 3, 3, null), Status(h));
    }

    [Fact]
    public void A_share_that_stops_answering_is_tried_again_after_five_minutes()
    {
        using var h = WithShare(h => h.Files.OfflineRoots.Add(Share));
        Assert.Equal((ContentPhase.Paused, 1, 3, @"a drive can't be reached (\\nas\jobs)"), Status(h));
        Assert.Equal(1, h.Files.ReadPaths.Count(p => p.StartsWith(Share, StringComparison.Ordinal))); // one try, then left alone
        h.Change(Local, "edited");
        h.Pass(10_000);
        Assert.Equal("edited", h.Doc(Local)!.Body);
        h.Files.OfflineRoots.Clear();
        h.Pass(300_000, step: 5000);
        h.Settle();
        Assert.Equal(("first", "second"), (h.Doc(A)!.Body, h.Doc(B)!.Body));
        Assert.Equal((ContentPhase.UpToDate, 3, 3, null), Status(h));
    }

    [Fact]
    public void Held_files_that_go_away_are_waited_for_no_longer()
    {
        using var h = WithShare(h => h.Files.OfflineRoots.Add(Share)); // one of the two was tried, the other still waits its turn
        h.Delete(A);
        h.Pass(3000);
        Assert.Equal((ContentPhase.Paused, 1, 2), (h.Content.Status.Phase, h.Content.Status.Done, h.Content.Status.Total));
        h.Delete(B);
        h.Pass(3000);
        Assert.Equal((ContentPhase.UpToDate, 1, 1, null), Status(h));
        Assert.Equal(0, h.Follower.Waiting);
    }

    [Fact]
    public void Held_files_keep_their_place_when_ids_move_and_are_queued_once_by_a_reconcile()
    {
        using var h = WithShare(h => h.Files.OfflineRoots.Add(Share));
        h.Delete(Local); // so that a Compact moves the share's ids
        h.Settle();
        h.Compact();
        h.Pass(3000);
        Assert.Equal((ContentPhase.Paused, 0, 2), (h.Content.Status.Phase, h.Content.Status.Done, h.Content.Status.Total));
        var settings = h.Settings.Clone();
        settings.ExcludeFolders.Add(@"C:\Users\Me\Old");
        h.Content.Apply(settings); // every file is looked at again
        h.Pass(3000);
        Assert.Equal((ContentPhase.Paused, 0, 2), (h.Content.Status.Phase, h.Content.Status.Done, h.Content.Status.Total));
        h.Files.OfflineRoots.Clear();
        h.Pass(300_000, step: 5000);
        h.Settle();
        Assert.Equal(("first", "second"), (h.Doc(A)!.Body, h.Doc(B)!.Body));
        Assert.Equal((ContentPhase.UpToDate, 2, 2, null), Status(h));
    }

    [Fact]
    public void A_letter_that_is_not_connected_does_not_hold_up_its_share()
    {
        // Z: is \\nas\jobs too. Windows shows it as disconnected; the share itself answers.
        var options = new ContentIndexOptions
        {
            VolumeResolver = p => p.StartsWith("Z:", StringComparison.OrdinalIgnoreCase)
                ? (@"unc:\\NAS\JOBS", p.Length > 2 ? p[2..].Trim('\\') : "", @"Z:\")
                : Harness.Resolve(p),
        };
        using var h = WithShare(h =>
        {
            h.File(@"Z:\only here.txt", "through the letter");
            h.Gate.Set("Z:", RootStatus.Offline);
        }, options);
        Assert.Equal(("first", "second"), (h.Doc(A)!.Body, h.Doc(B)!.Body));
        Assert.DoesNotContain(h.Files.ReadPaths, p => p.StartsWith("Z:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal((ContentPhase.Paused, 3, 4, @"a drive can't be reached (Z:\)"), Status(h));
        h.Gate.Set("Z:", RootStatus.Ready);
        h.Settle();
        Assert.Equal((ContentPhase.UpToDate, 4, 4, null), Status(h));
    }

    [Fact]
    public void What_the_status_says_about_files_that_wait()
    {
        Assert.Null(ContentFollower.HeldReason([], []));
        Assert.Equal(@"a drive can't be reached (E:\)", ContentFollower.HeldReason([@"E:\"], [Share]));
        Assert.Equal(@"2 drives can't be reached (\\nas\art, \\nas\jobs)", ContentFollower.HeldReason([@"\\nas\art", Share], []));
        Assert.Equal("4 drives can't be reached (a, b, c…)", ContentFollower.HeldReason(["a", "b", "c", "d"], []));
        Assert.Equal(@"files on a network drive hung (\\nas\jobs); nothing more is read there until the app starts again", ContentFollower.HeldReason([], [Share]));
        Assert.Equal(@"Paused: a drive can't be reached (E:\) · read 1 of 3 documents",
            ContentPresentation.Progress(new ContentStatus(ContentPhase.Paused, 1, 3, 0, 0, 0, null, @"a drive can't be reached (E:\)", Linked: true)));
    }

    [Fact]
    public void A_drive_windows_wants_to_eject_is_left_alone_and_read_on_when_it_stays()
    {
        var s = Harness.DefaultSettings();
        s.Folders.Add(@"E:\");
        using var h = new Harness(s, gate: names => new RootGate(names));
        var ready = new RootState(RootStatus.Ready, HasEntries: true, Complete: true);
        h.Names.RootStates["C:"] = ready; // E: isn't among the manager's roots: it has let go of it
        h.Folder(@"C:\Users\Me");
        h.File(Local, "local words");
        h.File(@"E:\a.txt", "on the stick");
        h.Start();
        h.Settle();
        Assert.Equal([Local], h.Files.ReadPaths);
        Assert.Equal((ContentPhase.Paused, 1, 2, @"a drive can't be reached (E:\)"), Status(h));
        h.Names.RootStates["E:"] = ready;
        h.Settle();
        Assert.Equal("on the stick", h.Doc(@"E:\a.txt")!.Body);
        Assert.Equal((ContentPhase.UpToDate, 2, 2, null), Status(h));
    }
}

/// <summary>A drive Windows wants to eject while a file on it is being read.</summary>
[Collection(TimingCollection.Name)]
public class LetGoTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("anything-letgo-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Reads that keep their file open, for nobody else to use, until they are cancelled.</summary>
    sealed class HoldingSource : IContentSource
    {
        public readonly SemaphoreSlim Opened = new(0);
        public volatile bool HoldNothing;
        public int Reads;

        public ContentRead Read(ExtractRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            using var file = new FileStream(request.FullPath, FileMode.Open, FileAccess.Read, FileShare.None);
            Opened.Release();
            if (!HoldNothing)
            {
                ct.WaitHandle.WaitOne(60_000);
                ct.ThrowIfCancellationRequested();
            }
            return new ContentRead(new ExtractedDoc { Kind = request.Kind, Status = DocStatus.Ok, Body = "words" }, request.ExpectedSize, request.ExpectedModifiedUtc, false, false);
        }

        public bool TryStat(string fullPath, out long size, out long modifiedUtc, out FileAttributes attributes)
        {
            (size, modifiedUtc, attributes) = (10, 10, FileAttributes.Normal);
            return true;
        }
    }

    string Write(string name)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, "words");
        return path;
    }

    static ReadJob Job(string path, string root, bool network) => new()
    {
        FileId = 1, Generation = 0, Key = ContentKeys.Of("path:", path), Volume = 0, RelativePath = path, RootName = root, RootPath = root,
        Share = "path:" + root, Network = network,
        Request = new ExtractRequest(path, ContentKind.Text, 10, 10, network, false, long.MaxValue, ExtractLimits.Local),
    };

    static bool IsFree(string path)
    {
        try { using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); return true; }
        catch (IOException) { return false; }
    }

    [Fact]
    public void The_file_being_read_on_a_drive_is_closed_at_once_and_no_other()
    {
        var source = new HoldingSource();
        int probes = 0;
        using var s = new ReadScheduler(source, CrashMarker.InMemory(), new ReadSchedulerOptions { ProbeRoot = (_, _) => { probes++; return 0; } });
        string onStick = Write("stick.txt"), onShare = Write("share.txt");
        Assert.True(s.Start(Job(onStick, "E:", network: false)));
        Assert.True(s.Start(Job(onShare, @"\\nas\jobs", network: true)));
        Assert.True(source.Opened.Wait(30_000) && source.Opened.Wait(30_000), "the files were not opened");
        s.LetGo("D:", 2000);
        Assert.False(IsFree(onStick));

        s.LetGo("e:", 30_000);
        Assert.True(IsFree(onStick), "the file is still open");
        Assert.False(IsFree(onShare));
        Assert.True(SpinWait.SpinUntil(() => !s.Results.IsEmpty, 30_000));
        Assert.True(s.Results.TryDequeue(out var o));
        Assert.Equal((ReadResultKind.Cancelled, "E:"), (o!.Kind, o.Job.RootName));
        Assert.True(s.CanStart(network: false)); // the lane goes on with other drives' files
        Assert.False(s.CanStart(network: true));
        Assert.Equal(0, probes); // asking whether the drive answers would open it again
        Assert.Null(s.LocalStopped);
    }

    [Fact]
    public void An_eject_finds_no_file_open_and_reading_goes_on_when_the_drive_stays()
    {
        const int QueryRemove = 0x8001, QueryRemoveFailed = 0x8002;
        string file = Write("a.txt"), database = Directory.CreateTempSubdirectory("anything-letgo-db-").FullName;
        var source = new HoldingSource();
        var store = new FakeStore();
        using var names = new IndexManager { DriveSource = () => [], LetterSource = () => 0 };
        var settings = Harness.DefaultSettings();
        settings.Folders = [_dir];
        // The temp folder as a drive of its own: the program folders above it are never read inside. Nor is anything while
        // running as administrator, as GitHub's runner does.
        var content = new ContentIndex(() => store.Reopen(), source, roots: null, NoPowerPolicy.Instance, new ContentIndexOptions(IgnoreElevation: true)
        {
            VolumeResolver = p => p.StartsWith(_dir, StringComparison.OrdinalIgnoreCase) ? ("path:T:", p[_dir.Length..].Trim('\\'), @"T:\") : Harness.Resolve(p),
            RecentItems = () => [],
        });
        try
        {
            names.Start(new IndexSettings { IndexNtfsVolumes = false, Folders = [_dir], DatabasePath = Path.Combine(database, "Anything.db") });
            Assert.True(SpinWait.SpinUntil(() => names.State == IndexState.Ready, 30_000), "the names were not read");
            content.Start(names, settings);
            Assert.True(source.Opened.Wait(30_000), "the file was not opened");
            Assert.False(IsFree(file));

            Send(names, QueryRemove);
            Assert.True(IsFree(file), "the file is still open when Windows gets its answer");
            Assert.True(SpinWait.SpinUntil(() => content.Status is { Phase: ContentPhase.Paused, Reason: not null }, 30_000), $"{content.Status}");
            Assert.StartsWith("a drive can't be reached (", content.Status.Reason);
            Assert.Equal(1, Volatile.Read(ref source.Reads));

            source.HoldNothing = true;
            Send(names, QueryRemoveFailed);
            Assert.True(SpinWait.SpinUntil(() => store.Live().Count == 1, 60_000), $"{content.Status}");
            Assert.Equal("words", Assert.Single(store.Live()).Doc.Body);
            Assert.True(SpinWait.SpinUntil(() => content.Status is { Phase: ContentPhase.UpToDate, Total: 1 }, 30_000), $"{content.Status}");
        }
        finally
        {
            content.Stop(TimeSpan.FromSeconds(5));
            names.Dispose();
            try { Directory.Delete(database, true); } catch (IOException) { }
        }
    }

    /// <summary>What Windows sends the window of a program that watches a drive.</summary>
    static unsafe void Send(IndexManager names, int what)
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var devices = (DeviceWatcher)typeof(IndexManager).GetField("_devices", Private)!.GetValue(names)!;
        var watches = (Dictionary<RootIndexer, IDisposable>)typeof(IndexManager).GetField("_removalWatches", Private)!.GetValue(names)!;
        DeviceWatcher.Watch watch;
        lock (watches) watch = (DeviceWatcher.Watch)watches.Values.Single();
        var b = new DeviceWatcher.DEV_BROADCAST_HANDLE
        {
            dbch_size = (uint)sizeof(DeviceWatcher.DEV_BROADCAST_HANDLE), dbch_devicetype = 6, dbch_hdevnotify = watch.Notify, dbch_nameoffset = -1,
        };
        SendMessageW(devices.Window, 0x0219, what, (nint)(&b));
    }

    [DllImport("user32.dll")]
    static extern nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
}
