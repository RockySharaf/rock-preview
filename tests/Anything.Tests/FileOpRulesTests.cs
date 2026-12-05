using Anything.Core;

namespace Anything.Tests;

/// <summary>When a rename or delete from the results has to let go of the previewed file first.</summary>
public sealed class FileOpRulesTests
{
    [Fact]
    public void ThePreviewedFileItselfIsTouched()
        => Assert.True(FileOpRules.Touches(@"C:\Music\song.mp3", [@"C:\Work\a.txt", @"c:\music\SONG.mp3"]));

    [Fact]
    public void AFileInsideATargetFolderIsTouched()
        => Assert.True(FileOpRules.Touches(@"C:\Music\Album\song.mp3", [@"C:\Music\"]));

    [Fact]
    public void AFolderWhoseNameOnlyStartsTheSameIsNot()
        => Assert.False(FileOpRules.Touches(@"C:\Music2\song.mp3", [@"C:\Music"]));

    [Fact]
    public void NothingPreviewedOrNoTargetsTouchesNothing()
    {
        Assert.False(FileOpRules.Touches(null, [@"C:\Music"]));
        Assert.False(FileOpRules.Touches(@"C:\Music\song.mp3", []));
        Assert.False(FileOpRules.Touches(@"C:\Music\song.mp3", ["", @"\"]));
    }

    [Fact]
    public void APathNotFoundThatIsNotThereHasGone()
    {
        Assert.True(FileOpRules.IsGone(unchecked((int)0x80070002), exists: false));
        Assert.True(FileOpRules.IsGone(unchecked((int)0x80070003), exists: false));
    }

    [Fact]
    public void APathStillThereOrAnotherFailureIsReported()
    {
        Assert.False(FileOpRules.IsGone(unchecked((int)0x80070002), exists: true)); // too long for the shell, say
        Assert.False(FileOpRules.IsGone(unchecked((int)0x80070035), exists: false)); // the network path wasn't found
    }

    // ---- the preview a delete let go of ---------------------------------------------------------------------------

    [Fact]
    public void ACancelledOrFailedDeleteShowsThePreviewAgain()
        => Assert.True(FileOpRules.ShowPreviewAgain(done: false, [], released: @"C:\Music\song.mp3", shownNow: null));

    [Fact]
    public void ADoneDeleteDoesNot()
        => Assert.False(FileOpRules.ShowPreviewAgain(done: true, [], released: @"C:\Music\song.mp3", shownNow: null));

    [Fact]
    public void ASkippedPreviewedFileShowsAgain()
    {
        Assert.True(FileOpRules.ShowPreviewAgain(done: true, [@"c:\music\SONG.mp3"], released: @"C:\Music\song.mp3", shownNow: null));
        Assert.True(FileOpRules.ShowPreviewAgain(done: true, [@"C:\Music"], released: @"C:\Music\song.mp3", shownNow: null)); // its folder was skipped
        Assert.False(FileOpRules.ShowPreviewAgain(done: true, [@"C:\Work\a.txt"], released: @"C:\Music\song.mp3", shownNow: null));
    }

    [Fact]
    public void NothingShowsAgainWhenSomethingElseIsPreviewed()
        => Assert.False(FileOpRules.ShowPreviewAgain(done: false, [], released: @"C:\Music\song.mp3", shownNow: @"C:\Work\a.txt"));

    [Fact]
    public void NothingShowsAgainWhenNothingWasLetGo()
        => Assert.False(FileOpRules.ShowPreviewAgain(done: false, [@"C:\Music\song.mp3"], released: null, shownNow: null));

    // ---- when the folder view's delete (which never says it has ended) looks over ------------------------------------

    [Fact]
    public void TheDeleteIsOverOnceTheShellsWindowHasStayedGone()
        => Assert.True(FileOpRules.DeleteLooksOver(shellWindowSeen: true, shellWindowNow: false, elapsedMs: 4_000, sinceShellWindowMs: FileOpRules.GoneQuietMs));

    [Fact]
    public void TheGapBetweenTheQuestionAndTheProgressIsNotTheEnd()
        => Assert.False(FileOpRules.DeleteLooksOver(shellWindowSeen: true, shellWindowNow: false, elapsedMs: 20_000, sinceShellWindowMs: 900)); // measured 0.9 s

    [Fact]
    public void NotWhileItShows()
    {
        Assert.False(FileOpRules.DeleteLooksOver(shellWindowSeen: true, shellWindowNow: true, elapsedMs: 120_000, sinceShellWindowMs: 0));
        Assert.False(FileOpRules.DeleteLooksOver(shellWindowSeen: false, shellWindowNow: true, elapsedMs: 120_000, sinceShellWindowMs: 0));
    }

    [Fact]
    public void WithNoWindowOnlyAfterTheQuietTime()
    {
        Assert.False(FileOpRules.DeleteLooksOver(shellWindowSeen: false, shellWindowNow: false, elapsedMs: FileOpRules.ComebackQuietMs - 1, sinceShellWindowMs: long.MaxValue));
        Assert.True(FileOpRules.DeleteLooksOver(shellWindowSeen: false, shellWindowNow: false, elapsedMs: FileOpRules.ComebackQuietMs, sinceShellWindowMs: long.MaxValue));
    }

    // ---- which of the shell's windows are the folder view's delete's -------------------------------------------------

    [Fact]
    public void AWindowThatCameWithTheDeleteCounts()
    {
        Assert.True(FileOpRules.CountsForDelete(openBeforeDelete: false, isProgressWindow: false)); // its question
        Assert.True(FileOpRules.CountsForDelete(openBeforeDelete: false, isProgressWindow: true));  // its progress
    }

    [Fact]
    public void AWindowOpenBeforeItIsSomeoneElses() // a Properties window, a message box
        => Assert.False(FileOpRules.CountsForDelete(openBeforeDelete: true, isProgressWindow: false));

    [Fact]
    public void TheSharedProgressWindowStillCounts() // a long copy's progress may carry the delete's too
        => Assert.True(FileOpRules.CountsForDelete(openBeforeDelete: true, isProgressWindow: true));

    // ---- when the folder view's delete has settled for the window (a second Delete, the preview) -----------------------

    [Fact]
    public void TheDeleteSettlesOnceItsThreadHasEndedWhateverTheProgressWindowDoes() // a No, a cancel, the end
        => Assert.True(FileOpRules.DeleteSettled(looksOver: false, threadsStarted: 1, threadsAlive: 0, shellThreads: 1, shellThreadsAlive: 0));

    [Fact]
    public void NotWhileItsThreadRuns() // its question, its items going, a "file in use" box
        => Assert.False(FileOpRules.DeleteSettled(looksOver: false, threadsStarted: 1, threadsAlive: 1, shellThreads: 1, shellThreadsAlive: 1));

    [Fact]
    public void NorWhenTheWindowRuleSaysOverWhileItsThreadRuns()
    {
        // The window rule let go 2 s before the thread ended (measured), at its 10-minute cap, and with no window in a big
        // delete's first 10 s: a second Delete then started a second delete of items still listed.
        Assert.False(FileOpRules.DeleteSettled(looksOver: true, threadsStarted: 1, threadsAlive: 1, shellThreads: 1, shellThreadsAlive: 1));
        Assert.True(FileOpRules.DeleteSettled(looksOver: true, threadsStarted: 1, threadsAlive: 0, shellThreads: 1, shellThreadsAlive: 0));
    }

    [Fact]
    public void AnotherThreadBornWithItDoesntHoldItBack() // the thread pool's, .NET's: only the shell's thread counts
    {
        Assert.True(FileOpRules.DeleteSettled(looksOver: false, threadsStarted: 2, threadsAlive: 1, shellThreads: 1, shellThreadsAlive: 0));
        Assert.False(FileOpRules.DeleteSettled(looksOver: false, threadsStarted: 2, threadsAlive: 1, shellThreads: 1, shellThreadsAlive: 1));
    }

    [Fact]
    public void AShellThreadThatLivesOnHoldsItBackForHalfAnHourAtMost() // a shell extension's own thread, born with the delete
    {
        Assert.False(FileOpRules.DeleteSettled(looksOver: true, threadsStarted: 2, threadsAlive: 1, shellThreads: 2, shellThreadsAlive: 1,
            elapsedMs: FileOpRules.SettleMaxMs - 1));
        Assert.True(FileOpRules.DeleteSettled(looksOver: true, threadsStarted: 2, threadsAlive: 1, shellThreads: 2, shellThreadsAlive: 1,
            elapsedMs: FileOpRules.SettleMaxMs));
        Assert.Equal(30 * 60 * 1000, FileOpRules.SettleMaxMs);
    }

    [Fact]
    public void WithNoShellThreadSeenTheThreadsItStartedOrTheWindowRule() // another Windows
    {
        Assert.True(FileOpRules.DeleteSettled(looksOver: false, threadsStarted: 1, threadsAlive: 0, shellThreads: 0, shellThreadsAlive: 0));
        Assert.False(FileOpRules.DeleteSettled(looksOver: false, threadsStarted: 1, threadsAlive: 1, shellThreads: 0, shellThreadsAlive: 0));
        Assert.True(FileOpRules.DeleteSettled(looksOver: true, threadsStarted: 1, threadsAlive: 1, shellThreads: 0, shellThreadsAlive: 0));
        Assert.False(FileOpRules.DeleteSettled(looksOver: false, threadsStarted: 0, threadsAlive: 0, shellThreads: 0, shellThreadsAlive: 0));
        Assert.True(FileOpRules.DeleteSettled(looksOver: true, threadsStarted: 0, threadsAlive: 0, shellThreads: 0, shellThreadsAlive: 0));
    }

    [Fact]
    public void TheThreadsACallStartedAreThoseNotThereBefore()
    {
        Assert.Equal([40, 41], FileOpRules.ThreadsStarted(new HashSet<int> { 10, 11, 12 }, [11, 12, 40, 41]));
        Assert.Empty(FileOpRules.ThreadsStarted(new HashSet<int> { 10, 11 }, [10])); // one ended meanwhile: nothing started
    }

    [Fact]
    public void ADeleteHoldsItsItemsNotTheRestOfTheFolder()
    {
        // 1,200 of a folder's 2,000 files: the 800 left stay free for the preview and another Delete while it runs.
        var selected = Enumerable.Range(0, 1200).Select(i => $@"D:\Work\file_{i:D4}.bin").ToList();
        var holds = FileOpRules.DeleteHolds(selected, @"D:\Work", @"D:\Work");
        Assert.Equal(1200, holds.Count);
        Assert.True(holds.Touches(@"D:\Work\file_0000.bin"));
        Assert.True(holds.Touches(@"D:\Work\FILE_1199.BIN"));
        Assert.False(holds.Touches(@"D:\Work\file_1200.bin"));
        Assert.False(holds.Touches(@"D:\Work"));
    }

    [Fact]
    public void ASelectionTooBigToReadWholeHoldsItsFolder()
    {
        var read = Enumerable.Range(0, FileOpRules.DeleteReadMax + 1).Select(i => $@"D:\Big\file_{i}.bin").ToList();
        var holds = FileOpRules.DeleteHolds(read, @"D:\Big", @"D:\Big");
        Assert.False(holds.IsEverything);
        Assert.True(holds.Touches(@"D:\Big\one that wasn't read.bin"));
        Assert.False(holds.Touches(@"D:\Other\file_1.bin"));
    }

    [Fact]
    public void InALibraryOrSearchResultsASelectionTooBigToReadWholeHoldsEverything()
    {
        // A library lists items from many folders and has no folder of its own: the 10,001 read were all in one place,
        // the rest could be anywhere (a second location's 3,000 files still waiting to go).
        var read = Enumerable.Range(0, FileOpRules.DeleteReadMax + 1).Select(i => $@"D:\Photos\img_{i}.jpg").ToList();
        var holds = FileOpRules.DeleteHolds(read, @"::{031E4825-7B94-4DC3-B131-E946B44C8DD5}\Pictures.library-ms", folder: null);
        Assert.True(holds.IsEverything);
        Assert.True(holds.Touches(@"E:\More photos\still waiting.jpg"));
        Assert.False(holds.Touches(null));
        // Read whole, it holds exactly its items there too.
        Assert.False(FileOpRules.DeleteHolds(read.Take(FileOpRules.DeleteReadMax).ToList(), "search-ms:query=img", null).IsEverything);
    }

    [Fact]
    public void ItemsWithoutAPathHoldThePlaceShown() // a phone's
        => Assert.True(FileOpRules.DeleteHolds([], @"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}\phone", null).Touches(@"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}\phone\photo.jpg"));

    // ---- a second Delete while the first is still taking the items away -------------------------------------------

    static TouchedPaths Selection(params string[] paths) => new(paths);

    [Fact]
    public void ADeleteOfItemsStillBeingDeletedIsRefused()
    {
        var underWay = new[] { new TouchedPaths([@"D:\Work\a.txt", @"D:\Work\b.txt"]) };
        Assert.True(FileOpRules.RepeatsADelete(Selection(@"D:\Work\a.txt", @"D:\Work\b.txt"), underWay));
        Assert.True(FileOpRules.RepeatsADelete(Selection(@"D:\Work\b.txt", @"D:\Work\c.txt"), underWay)); // any of them
        Assert.True(FileOpRules.RepeatsADelete(Selection(@"D:\Work\x.txt"), [new TouchedPaths([@"D:\Work"])])); // a big selection holds its folder
        Assert.True(FileOpRules.RepeatsADelete(Selection(@"D:\Work"), underWay)); // their folder, from the folder above
    }

    [Fact]
    public void OtherItemsOrNothingUnderWayAreNot()
    {
        Assert.False(FileOpRules.RepeatsADelete(Selection(@"D:\Work\c.txt"), [new TouchedPaths([@"D:\Work\a.txt"])]));
        Assert.False(FileOpRules.RepeatsADelete(Selection(@"D:\Work\a.txt"), []));
        Assert.False(FileOpRules.RepeatsADelete(Selection(), [new TouchedPaths([@"D:\Work"])]));
        Assert.False(FileOpRules.RepeatsADelete(Selection(@"D:\Work\Sub"), [new TouchedPaths([@"D:\Work\Subway.txt"])]));
    }

    [Fact]
    public void ASelectionTooBigToReadWholeWaitsForADeleteInItsFolder()
    {
        // 20,000 files by name: the last 5,000 being recycled (held exactly), then Ctrl+A and Delete. The first 10,001
        // read hold none of them, yet the delete would take all 20,000, the 5,000 too.
        var underWay = new[] { new TouchedPaths(Enumerable.Range(15_000, 5_000).Select(i => $@"D:\Big\file_{i:D5}.bin")) };
        var read = Enumerable.Range(0, FileOpRules.DeleteReadMax + 1).Select(i => $@"D:\Big\file_{i:D5}.bin").ToList();
        Assert.True(FileOpRules.RepeatsADelete(FileOpRules.DeleteHolds(read, @"D:\Big", @"D:\Big"), underWay));
        Assert.False(FileOpRules.RepeatsADelete(FileOpRules.DeleteHolds(read, @"D:\Big", @"D:\Big"), [])); // nothing under way: deleted at once
        // Read whole, it is known not to take any of them.
        var whole = read.Take(FileOpRules.DeleteReadMax).ToList();
        Assert.False(FileOpRules.RepeatsADelete(FileOpRules.DeleteHolds(whole, @"D:\Big", @"D:\Big"), underWay));
    }

    [Fact]
    public void ASelectionTooBigToReadWholeInAnotherFolderGoesAhead()
    {
        // 30,000 files in D:\A still being recycled (its folder held), then in the same tab Ctrl+A over 12,000 in E:\B.
        var underWay = new[] { new TouchedPaths([@"D:\A"]) };
        var read = Enumerable.Range(0, FileOpRules.DeleteReadMax + 1).Select(i => $@"E:\B\file_{i:D5}.bin").ToList();
        Assert.False(FileOpRules.RepeatsADelete(FileOpRules.DeleteHolds(read, @"E:\B", @"E:\B"), underWay));
    }

    [Fact]
    public void InALibraryASelectionTooBigToReadWholeWaitsForAnyDeleteUnderWay()
    {
        // Its unread items could be anywhere, the ones still being deleted too.
        var read = Enumerable.Range(0, FileOpRules.DeleteReadMax + 1).Select(i => $@"E:\B\file_{i:D5}.bin").ToList();
        var everything = FileOpRules.DeleteHolds(read, @"::{031E4825-7B94-4DC3-B131-E946B44C8DD5}\Documents.library-ms", null);
        Assert.True(FileOpRules.RepeatsADelete(everything, [new TouchedPaths([@"D:\A\a.txt"])]));
        Assert.False(FileOpRules.RepeatsADelete(everything, []));
        // And while such a delete runs, any other in that view waits for it.
        Assert.True(FileOpRules.RepeatsADelete(Selection(@"F:\x.txt"), [everything]));
        Assert.False(FileOpRules.RepeatsADelete(Selection(), [everything])); // nothing with a path
    }

    // ---- the files a delete is still working on ---------------------------------------------------------------------

    [Fact]
    public void AFileBeingDeletedOrInsideAFolderBeingDeletedIsHeld()
    {
        var deleting = new TouchedPaths([@"C:\Work\a.txt", @"C:\Music\"]);
        Assert.True(deleting.Touches(@"C:\Work\a.txt"));
        Assert.True(deleting.Touches(@"C:\Music\Album\song.mp3"));
        Assert.True(deleting.Touches(@"C:\Music"));
        Assert.Equal(2, deleting.Count);
    }

    [Fact]
    public void CaseAndATrailingBackslashDontMatter()
        => Assert.True(new TouchedPaths([@"c:\work\Photos\"]).Touches(@"C:\WORK\photos\day\one.jpg\"));

    [Fact]
    public void ANameThatOnlyStartsTheSameOrAParentIsNot()
    {
        var deleting = new TouchedPaths([@"C:\Music", @"\\server\share\docs\plan.docx"]);
        Assert.False(deleting.Touches(@"C:\Music2\song.mp3"));
        Assert.False(deleting.Touches(@"C:\"));
        Assert.False(deleting.Touches(@"\\server\share\docs"));
        Assert.False(deleting.Touches(@"\\server"));
        Assert.True(deleting.Touches(@"\\server\share\docs\plan.docx"));
    }

    [Fact]
    public void NothingIsHeldWithoutPathsOrWithoutAFile()
    {
        Assert.False(new TouchedPaths([]).Touches(@"C:\Music\song.mp3"));
        Assert.False(new TouchedPaths(["", @"\"]).Touches(@"C:\Music\song.mp3"));
        Assert.False(new TouchedPaths([@"C:\Music"]).Touches(null));
        Assert.False(new TouchedPaths([@"C:\Music"]).Touches(""));
    }

    // ---- which navigation pane folders Rock Preview deletes itself ------------------------------------------------

    const uint Folder = 0x20000000, FileSystem = 0x40000000, Stream = 0x00400000, Link = 0x00010000, CanDelete = 0x00000020;
    const uint PlainFolder = Folder | FileSystem | CanDelete; // as the tree reports a folder on disk (SFGAO_*)
    const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    [Fact]
    public void AFolderUnderItsDriveOrFolderIsPlain()
    {
        Assert.True(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Work\Old", @"D:\Work\Old", @"D:\Work"));
        Assert.True(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Work", @"d:\work\", @"D:\"));
    }

    [Fact]
    public void ANetworkFolderUnderItsShareIsPlain()
        => Assert.True(FileOpRules.IsPlainTreeFolder(PlainFolder, @"\\server\share\docs", @"\\server\share\docs", @"\\server\share"));

    [Fact]
    public void AShareOrAServerIsNot()
    {
        // Network > SERVER > share: a file-system folder under a network path, but a share has no Delete of its own.
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"\\NAS\photos", @"\\NAS\photos", @"\\NAS"));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"\\NAS\photos\", @"\\NAS\photos", @"\\NAS"));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"\\NAS", @"\\NAS", @"\\NAS"));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"\\wsl.localhost\Ubuntu", @"\\wsl.localhost\Ubuntu", @"\\wsl.localhost"));
        Assert.True(FileOpRules.IsPlainTreeFolder(PlainFolder, @"\\NAS\photos\2024", @"\\NAS\photos\2024", @"\\NAS\photos"));
    }

    [Fact]
    public void AFolderTheShellOffersNoDeleteForIsNot() // measured: a share root has FOLDER and FILESYSTEM, not CANDELETE
    {
        Assert.False(FileOpRules.IsPlainTreeFolder(Folder | FileSystem, @"D:\Work\Old", @"D:\Work\Old", @"D:\Work"));
        Assert.False(FileOpRules.IsPlainTreeFolder(Folder | FileSystem, @"\\localhost\E$", @"\\localhost\E$", @"\\localhost"));
    }

    [Fact]
    public void PinsLibrariesAndThisPcItemsAreNot()
    {
        // Under Quick access, a library, or This PC: their own Delete may mean something else, and is left to the tree.
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Work", @"D:\Work", "::{679F85CB-0220-4080-B29B-5540CC05AAB6}"));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Photos", @"D:\Photos", @"::{031E4825-7B94-4DC3-B131-E946B44C8DD5}\Pictures.library-ms"));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Downloads", @"D:\Downloads", ThisPc));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Work", @"D:\Work", null)); // a root of the tree
        // A folder whose parsing name isn't its path (shown through a library, say).
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Work\Old", ThisPc + @"\D:\Work\Old", @"D:\Work"));
    }

    [Fact]
    public void ZipsShortcutsRootsAndVirtualFoldersAreNot()
    {
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder | Stream, @"D:\Work\a.zip", @"D:\Work\a.zip", @"D:\Work"));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder | Link, @"D:\Work\Old.lnk", @"D:\Work\Old.lnk", @"D:\Work"));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\", @"D:\", ThisPc));
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\", @"D:\", @"D:\"));
        Assert.False(FileOpRules.IsPlainTreeFolder(Folder, null, "::{645FF040-5081-101B-9F08-00AA002F954E}", "::{00000000-0000-0000-0000-000000000000}"));
        Assert.False(FileOpRules.IsPlainTreeFolder(FileSystem, @"D:\Work\a.txt", @"D:\Work\a.txt", @"D:\Work")); // not a folder
        Assert.False(FileOpRules.IsPlainTreeFolder(PlainFolder, @"D:\Work\Old", @"D:\Work\Old", @"\\?\D:\Work"));
    }
}
