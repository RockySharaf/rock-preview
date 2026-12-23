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
    internal static void Send(DriveUse use, nint notify, int what)
    {
        var b = new DeviceWatcher.DEV_BROADCAST_HANDLE
        {
            dbch_size = (uint)sizeof(DeviceWatcher.DEV_BROADCAST_HANDLE), dbch_devicetype = 6, dbch_hdevnotify = notify, dbch_nameoffset = -1,
        };
        SendMessageW(use.Registration.Devices.Window, 0x0219, what, (nint)(&b));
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
        // Watched again: the next eject works too.
        nint again = Watched(use);
        Assert.NotEqual(notify, again);
        Send(use, again, QueryRemove);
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
    public void Once_disposed_it_says_nothing_more()
    {
        var use = new DriveUse(() => _dir, () => Say("closed"), () => Say("opened"));
        nint notify = Watched(use);
        var devices = use.Registration.Devices;
        use.Dispose();
        use.Dispose();
        Assert.Equal("", Said);
        Assert.NotEqual(0, notify);
        Assert.NotNull(devices);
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
