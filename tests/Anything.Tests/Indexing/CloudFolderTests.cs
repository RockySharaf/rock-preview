using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Indexing;
using static Anything.Tests.Indexing.DriveIndexingTestSupport;

namespace Anything.Tests.Indexing;

/// <summary>
/// Folders a cloud service syncs (OneDrive, Dropbox, iCloud): Windows marks them as reparse points, as it does links, but
/// what is in them is right there. Made here as those services make them (the Cloud Files API, in a temp folder); on a PC
/// where that can't be done the tests with a real one have nothing to check and pass.
/// </summary>
public sealed unsafe class CloudFolderTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("anything-cloud-").FullName;
    readonly string _sync;
    readonly bool _registered;

    public CloudFolderTests()
    {
        _sync = At("OneDrive - Test");
        Write(At("plain.txt"));
        Write(At(@"OneDrive - Test\Documents\report.docx"), "hello");
        Write(At(@"OneDrive - Test\Documents\Invoices\inv-1.pdf"), "a bill");
        Write(At(@"OneDrive - Test\Photos\Album\2026\cat.jpg"), "a cat");
        _registered = Register(_sync);
    }

    public void Dispose()
    {
        if (_registered) CfUnregisterSyncRoot(_sync);
        FolderCatchUpTests.Tidy(_root);
    }

    string At(string relative) => Path.Combine(_root, relative);

    /// <summary>Marks the folders as the service does once they are synced, those inside first. False: nothing to test here.</summary>
    bool Synced() => _registered && Array.TrueForAll([@"Documents\Invoices", "Documents", @"Photos\Album\2026", @"Photos\Album", "Photos"], f => Placeholder(Path.Combine(_sync, f)));

    static readonly string[] All =
    [
        "OneDrive - Test", @"OneDrive - Test\Documents", @"OneDrive - Test\Documents\Invoices",
        @"OneDrive - Test\Documents\Invoices\inv-1.pdf", @"OneDrive - Test\Documents\report.docx",
        @"OneDrive - Test\Photos", @"OneDrive - Test\Photos\Album", @"OneDrive - Test\Photos\Album\2026", @"OneDrive - Test\Photos\Album\2026\cat.jpg",
        "plain.txt",
    ];

    [Fact]
    public void Everything_in_a_synced_folder_is_found_and_kept_current()
    {
        if (!Synced()) return;
        Assert.True((Directory.CreateDirectory(_root).EnumerateDirectories().Single().Attributes & FileAttributes.ReparsePoint) != 0,
            "not marked as Windows marks a synced folder: nothing is tested");
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);
        Assert.Equal(Expected(_root, All), Paths(host.Index));
        // In the index it is an ordinary folder: one that is a reparse point there is a link, with nothing below it.
        Assert.DoesNotContain(Enumerable.Range(0, host.Index.Count), i => host.Index.IsAlive(i) && (host.Index.Attributes(i) & FileAttributes.ReparsePoint) != 0);

        root.StartMonitoring();
        Write(At(@"OneDrive - Test\Documents\Invoices\inv-2.pdf"));
        Assert.True(WaitFor(() => Paths(host.Index).Contains(At(@"OneDrive - Test\Documents\Invoices\inv-2.pdf"))), "a new file in it didn't show");
    }

    [Fact]
    public void A_synced_folder_that_appears_comes_with_everything_in_it()
    {
        // Moved in from another synced folder: read anew, as one folder that has just appeared.
        string album = At(@"OneDrive - Test\Photos\Album"), documents = At(@"OneDrive - Test\Documents");
        if (!Synced()) return;
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, documents);
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Directory.Move(album, Path.Combine(documents, "Album"));
        Assert.True(WaitFor(() => Paths(host.Index).Contains(Path.Combine(documents, @"Album\2026\cat.jpg"))), "what is in it didn't show");
    }

    [Theory]
    [InlineData("OneDrive - Test", true)]
    [InlineData("work", true)] // an ordinary folder with a synced one in it
    [InlineData("plain", false)]
    public void Followed_by_the_drive_s_own_list_of_changes_it_brings_a_new_reading_when_it_is_moved_in(string name, bool again)
    {
        // Listing it could make the service fetch what is in it; the drive's file table needs nobody for that.
        if (!Synced()) return;
        Write(At(@"plain\sub\a.txt"));
        if (name == "work") Directory.Move(_sync, Directory.CreateDirectory(At("work")).FullName + "\\OneDrive - Test");
        else if (name == "plain") FolderCatchUpTests.Junction(At(@"plain\link"), _sync); // a link isn't followed, wherever it leads
        var host = new NtfsVolumeIndexerLifecycleTests.Host();
        const long Elsewhere = 900; // a folder that isn't indexed
        // As the drive has them. Asked by its path, Windows leaves out the mark.
        var folder = new DirectoryInfo(_root).EnumerateDirectories(name).Single().Attributes;
        long number = NtfsCatchUpTests.Number(At(name));
        var volume = new NtfsVolumeIndexerLifecycleTests.FakeVolume
        {
            Records = _ => { var r = new VolumeRecords(); r.EnsureRoot(); return r; },
            Journal = read => read != 1 ? null :
            [
                .. NtfsVolumeIndexerLifecycleTests.UsnRecordBytes(number, Elsewhere, 100, name, UsnReason.RenameOldName, folder),
                .. NtfsVolumeIndexerLifecycleTests.UsnRecordBytes(number, VolumeRecords.RootRecord, 101, name, UsnReason.RenameNewName | UsnReason.Close, folder),
            ],
        };
        using var root = new NtfsVolumeIndexer(host, _root, volume);
        root.Scan(CancellationToken.None);
        root.StartMonitoring();
        Assert.True(WaitFor(() => Volatile.Read(ref volume.JournalReads) > 2));
        Assert.Contains(At(name), Paths(host.Index));
        Assert.Equal(again ? 1 : 0, host.Rescans);
        if (!again) Assert.Equal(Expected(_root, "plain", @"plain\link", @"plain\sub", @"plain\sub\a.txt"), Paths(host.Index));
        // Saved before it was read again, the next start reads everything: the journal has nothing of what is in it.
        lock (root.Sync) Assert.Equal(again, root.JournalPosition == default);
        if (again)
        {
            root.Scan(CancellationToken.None);
            lock (root.Sync) Assert.NotEqual(default, root.JournalPosition);
        }
        // For the clean-up.
        if (name == "work") Directory.Move(At(@"work\OneDrive - Test"), _sync);
        else if (name == "plain") Directory.Delete(At(@"plain\link"));
    }

    [Fact]
    public void What_is_only_in_the_cloud_is_left_there()
    {
        // A folder whose list the service fetches when it is first opened: with nobody to fetch it, opening it fails after
        // a long wait. Scanned, it gives what is on this PC, at once.
        if (!_registered || !Placeholder(At(@"OneDrive - Test\Documents"), onDemand: true)) return;
        var began = System.Diagnostics.Stopwatch.StartNew();
        var host = new ScanSessionTests.Host();
        using var root = new FolderIndexer(host, _root);
        root.Scan(CancellationToken.None);
        Assert.True(began.Elapsed < TimeSpan.FromSeconds(5), $"took {began.Elapsed}");
        Assert.Contains(At(@"OneDrive - Test\Documents\report.docx"), Paths(host.Index));
    }

    [Theory]
    [InlineData(0x9000001Au, false)] // IO_REPARSE_TAG_CLOUD
    [InlineData(0x9000101Au, false)] // IO_REPARSE_TAG_CLOUD_1, what OneDrive's folder has
    [InlineData(0x9000F01Au, false)] // IO_REPARSE_TAG_CLOUD_F
    [InlineData(0x80000021u, false)] // IO_REPARSE_TAG_ONEDRIVE
    [InlineData(0xA0000003u, true)] // a junction, or a volume mounted in a folder
    [InlineData(0xA000000Cu, true)] // a symbolic link
    [InlineData(0x9000001Cu, true)] // IO_REPARSE_TAG_PROJFS
    [InlineData(0u, true)]
    public void Links_and_synced_folders_are_told_apart_by_their_tag(uint tag, bool link)
    {
        Assert.Equal(link, FolderScanner.IsLink(FileAttributes.Directory | FileAttributes.ReparsePoint, tag));
        Assert.False(FolderScanner.IsLink(FileAttributes.Directory, tag));
    }

    // ---- the Cloud Files API ----

    [StructLayout(LayoutKind.Sequential)]
    struct Registration
    {
        public uint Size;
        public nint Name, Version, Identity;
        public uint IdentityLength;
        public nint FileIdentity;
        public uint FileIdentityLength;
        public Guid Provider;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Policies
    {
        public uint Size;
        public ushort Hydration, HydrationModifier, Population, PopulationModifier;
        public uint InSync, HardLink, PlaceholderManagement;
    }

    static bool Register(string folder)
    {
        try
        {
            fixed (char* name = "RockPreviewTests", version = "1")
            {
                byte id = 7;
                var r = new Registration { Size = (uint)sizeof(Registration), Name = (nint)name, Version = (nint)version, Identity = (nint)(&id), IdentityLength = 1, Provider = Guid.NewGuid() };
                var p = new Policies { Size = (uint)sizeof(Policies), Hydration = 2, Population = 2 };
                return CfRegisterSyncRoot(folder, &r, &p, 0) == 0;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    static bool Placeholder(string folder, bool onDemand = false)
    {
        nint h = CreateFileW(folder, 0xC0000000, 7, 0, 3, 0x02000000 | 0x00200000, 0);
        if (h == -1) return false;
        byte id = 1;
        int hr = CfConvertToPlaceholder(h, &id, 1, onDemand ? 4u : 1u, null, 0);
        CloseHandle(h);
        return hr == 0;
    }

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)] static extern int CfRegisterSyncRoot(string path, Registration* registration, Policies* policies, uint flags);
    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)] static extern int CfUnregisterSyncRoot(string path);
    [DllImport("cldapi.dll")] static extern int CfConvertToPlaceholder(nint file, void* id, uint idLength, uint flags, long* usn, nint overlapped);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
}
