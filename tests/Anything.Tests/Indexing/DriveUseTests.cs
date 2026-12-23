using System.Runtime.InteropServices;
using Anything.Core.Indexing;
using Anything.Core.Thumbs;

namespace Anything.Tests.Indexing;

/// <summary>
/// Files kept open on a drive that may be taken out (<see cref="DriveUse"/>): Windows' notifications are sent to its
/// window as Windows sends them, for a temp folder that stands for the drive. No real drive is ejected.
/// </summary>
public sealed unsafe class DriveUseTests : IDisposable
{
    const int QueryRemove = 0x8001, QueryRemoveFailed = 0x8002, RemoveComplete = 0x8004;

    readonly string _dir = Directory.CreateTempSubdirectory("anything-drive-").FullName;
    readonly List<string> _said = [];

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    void Say(string what) { lock (_said) _said.Add(what); }
    string Said { get { lock (_said) return string.Join(" ", _said); } }

    static nint Watched(DriveUse use)
    {
        nint notify = 0;
        Assert.True(SpinWait.SpinUntil(() => (notify = use.Registration.Notify) != 0, 10_000), "the drive isn't watched");
        return notify;
    }

    /// <summary>As Windows does: returns once the window has answered.</summary>
    internal static void Send(DriveUse use, nint notify, int what, string? guid = null)
    {
        var b = new DeviceWatcher.DEV_BROADCAST_HANDLE
        {
            dbch_size = (uint)sizeof(DeviceWatcher.DEV_BROADCAST_HANDLE), dbch_devicetype = 6, dbch_hdevnotify = notify, dbch_nameoffset = -1,
            dbch_eventguid = guid == null ? default : new(guid),
        };
        SendMessageW(use.Registration.Devices.Window, 0x0219, what, (nint)(&b));
    }

    void Says(string what)
    {
        SpinWait.SpinUntil(() => Said == what, 10_000);
        Assert.Equal(what, Said);
    }

    /// <summary>A drive arrived: which one Windows says matters to nobody here.</summary>
    static void Arrive(DriveUse use)
    {
        var volume = stackalloc uint[6];
        volume[0] = 24;
        volume[1] = 2; // DBT_DEVTYP_VOLUME
        SendMessageW(use.Registration.Devices.Window, 0x0219, 0x8000, (nint)volume);
    }

    [Fact]
    public void It_lets_go_before_Windows_gets_its_answer_and_goes_on_when_the_drive_stays()
    {
        using var use = new DriveUse(() => _dir, () => { Thread.Sleep(200); Say("closed"); }, () => Say("opened"));
        nint notify = Watched(use);
        Assert.Equal("", Said); // nothing is opened: it is open already
        Send(use, notify, QueryRemove);
        Assert.Equal("closed", Said);
        Send(use, notify, QueryRemove); // asked again: closed once
        Assert.Equal("closed", Said);
        Send(use, notify, QueryRemoveFailed);
        Assert.Equal("closed opened", Said);
        // Watched again (Windows may give it the old number): the next eject works too.
        Send(use, Watched(use), QueryRemove);
        Assert.Equal("closed opened closed", Said);
    }

    [Fact]
    public void After_an_eject_it_waits_for_the_drive_to_come_back()
    {
        string? drive = _dir;
        using var use = new DriveUse(() => drive, () => Say("closed"), () => Say("opened"));
        nint notify = Watched(use);
        Send(use, notify, QueryRemove);
        drive = Path.Combine(_dir, "not there");
        Send(use, notify, RemoveComplete);
        Assert.Equal("closed", Said);
        Arrive(use); // another drive
        Assert.Equal("closed", Said);
        drive = _dir;
        Arrive(use);
        Assert.Equal("closed opened", Said);
        Arrive(use);
        Assert.Equal("closed opened", Said);
        Watched(use);
    }

    [Fact]
    public void A_drive_pulled_out_without_a_word_is_let_go_of_too()
    {
        string? drive = _dir;
        using var use = new DriveUse(() => drive, () => Say("closed"), () => Say("opened"));
        nint notify = Watched(use);
        drive = null;
        Send(use, notify, RemoveComplete);
        Assert.Equal("closed", Said);
        drive = _dir;
        Arrive(use);
        Assert.Equal("closed opened", Said);
    }

    [Fact]
    public void A_drive_that_is_not_there_yet_is_watched_once_it_is()
    {
        string? drive = null;
        using var use = new DriveUse(() => drive, () => Say("closed"), () => Say("opened"));
        Arrive(use); // after the first look, which came first in line
        Assert.Equal(0, use.Registration.Notify);
        drive = _dir;
        Arrive(use);
        nint notify = use.Registration.Notify;
        Assert.NotEqual(0, notify);
        Assert.Equal("", Said); // never let go of: nothing to open again
        Send(use, notify, QueryRemove);
        Assert.Equal("closed", Said);
    }

    [Fact]
    public void A_drive_that_can_be_read_again_is_taken_up_even_if_nobody_says_so()
    {
        const int Custom = 0x8006;
        const string Lock = "50708874-c9af-11d1-8fef-00a0c9a06d32", Unlock = "9a8c3d68-d0cb-11d1-8fef-00a0c9a06d32",
            Dismount = "d16a55e8-1059-11d2-8ffd-00a0c9a06d32", Mount = "b5804878-1a96-11d2-8ffd-00a0c9a06d32";
        string? drive = _dir;
        using var use = new DriveUse(() => drive, () => Say("closed"), () => Say("opened"), againMs: 200);
        Send(use, Watched(use), Custom, Lock);
        Assert.Equal("closed", Said);
        Send(use, use.Registration.Notify, Custom, Unlock);
        Says("closed opened");

        // An encrypted stick that was locked, and is unlocked later: the watch hears nothing of that.
        nint notify = Watched(use);
        drive = Path.Combine(_dir, "not there");
        Send(use, notify, Custom, Lock);
        Send(use, notify, Custom, Dismount);
        Thread.Sleep(1500); // it has looked by then, after four times as long as usual, and again
        Assert.Equal("closed opened closed", Said);
        drive = _dir;
        Says("closed opened closed opened");

        // Mounted again, and watched again.
        notify = Watched(use);
        Send(use, notify, Custom, Dismount);
        Send(use, notify, Custom, Mount);
        Says("closed opened closed opened closed opened");
        Send(use, Watched(use), QueryRemove);
        Assert.Equal("closed opened closed opened closed opened closed", Said);
    }

    [Fact]
    public void A_drive_in_use_is_left_to_sleep()
    {
        int looks = 0;
        using var use = new DriveUse(() => { Interlocked.Increment(ref looks); return _dir; }, () => Say("closed"), () => Say("opened"), againMs: 50);
        Watched(use);
        int before = Volatile.Read(ref looks);
        Thread.Sleep(500);
        Assert.Equal((before, ""), (Volatile.Read(ref looks), Said));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // while the files are let go of
    public void Once_disposed_it_says_nothing_more(bool away)
    {
        var use = new DriveUse(() => _dir, () => Say("closed"), () => Say("opened"), againMs: 100);
        nint notify = Watched(use);
        if (away) Send(use, notify, QueryRemove);
        string said = Said;
        use.Dispose();
        Send(use, notify, away ? QueryRemoveFailed : QueryRemove);
        Arrive(use);
        Thread.Sleep(600);
        use.Dispose();
        Assert.Equal(away ? "closed" : "", said);
        Assert.Equal(said, Said);
    }

    [Fact]
    public void Windows_own_drive_and_shares_can_not_be_taken_out()
    {
        Assert.False(DriveUse.CanBeTakenOut(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.False(DriveUse.CanBeTakenOut(@"\\server\share\folder"));
        Assert.False(DriveUse.CanBeTakenOut(""));
        // Any other local drive may be an external disk, which reports as fixed.
        foreach (var other in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable
                     && !Environment.GetFolderPath(Environment.SpecialFolder.Windows).StartsWith(d.Name, StringComparison.OrdinalIgnoreCase)))
            Assert.True(DriveUse.CanBeTakenOut(Path.Combine(other.Name, "Thumbnails")), other.Name);
    }

    /// <summary>The thumbnail store itself: every file in its folder can be deleted, so none is open, once Windows has its answer.</summary>
    [Fact]
    public void The_thumbnail_store_has_no_file_open_once_it_let_go()
    {
        string folder = ThumbStore.FolderIn(_dir);
        using var service = new Anything.Preview.Thumbnails.ThumbnailService();
        Func<ThumbStore> open = () => ThumbStore.Open(folder);
        service.UseStore(open);
        service.WarmUp(TimeSpan.Zero, openStore: true);
        Assert.True(service.CurrentStore is { IsEnabled: true });
        Assert.False(Closed(Path.Combine(folder, "inflight.bin")));
        using var use = new DriveUse(() => _dir, () => service.UseStore(null).Wait(), () => service.UseStore(open));
        nint notify = Watched(use);
        Send(use, notify, QueryRemove);
        Assert.All(Directory.GetFiles(folder), file => Assert.True(Closed(file), file));
        Assert.False(service.KeepsStore);
        Send(use, notify, QueryRemoveFailed);
        service.WarmUp(TimeSpan.Zero, openStore: true);
        Assert.True(service.CurrentStore is { IsEnabled: true });
    }

    static bool Closed(string file)
    {
        try { using var f = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
        catch (IOException) { return false; }
    }

    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
}
