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

    // ---- a second Delete while the first is still taking the items away -------------------------------------------

    [Fact]
    public void ADeleteOfItemsStillBeingDeletedIsRefused()
    {
        var underWay = new[] { new TouchedPaths([@"D:\Work\a.txt", @"D:\Work\b.txt"]) };
        Assert.True(FileOpRules.RepeatsADelete([@"D:\Work\a.txt", @"D:\Work\b.txt"], underWay));
        Assert.True(FileOpRules.RepeatsADelete([@"D:\Work\b.txt", @"D:\Work\c.txt"], underWay)); // any of them
        Assert.True(FileOpRules.RepeatsADelete([@"D:\Work\x.txt"], [new TouchedPaths([@"D:\Work"])])); // a big selection holds its folder
    }

    [Fact]
    public void OtherItemsOrNothingUnderWayAreNot()
    {
        Assert.False(FileOpRules.RepeatsADelete([@"D:\Work\c.txt"], [new TouchedPaths([@"D:\Work\a.txt"])]));
        Assert.False(FileOpRules.RepeatsADelete([@"D:\Work\a.txt"], []));
        Assert.False(FileOpRules.RepeatsADelete([], [new TouchedPaths([@"D:\Work"])]));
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
