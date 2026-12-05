using Anything.Core;
using static Anything.Core.AsyncDropRules;

namespace Anything.Tests;

/// <summary>
/// Which drops and pastes the shell may run on its own thread (the window no longer freezing for the whole copy), when
/// such an operation counts as ended, what the drag source is told, and what follows a paste.
/// </summary>
public sealed class AsyncDropRulesTests
{
    static IReadOnlySet<string> Set(params string[] names) => new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    // What the shell's own data objects offer, as measured on Windows 11 (EnumFormatEtc): the parent folder's
    // GetUIObjectOf for three files (what Explorer's view drags and puts on the clipboard), and Rock Preview's own drag
    // out (ShellDragDrop.CreateDataObject). Both offer FileContents for the real files they name.
    static readonly IReadOnlySet<string> ExplorersFiles = Set(ShellIdList, HDrop, "FileName", FileContents, "FileNameW", FileGroupDescriptorW, "ZoneIdentifier");
    static readonly IReadOnlySet<string> RockPreviewsDragOut = Set(ShellIdList, PreferredDropEffect, HDrop, "FileName", FileContents, "FileNameW", FileGroupDescriptorW, "ZoneIdentifier");
    static readonly IReadOnlySet<string> ExplorersFolder = Set(ShellIdList, HDrop, "FileName", "FileNameW", "ZoneIdentifier");

    // ---- which data may drop on the shell's thread ----------------------------------------------------------------

    [Fact]
    public void AShellItemListWithoutVirtualFilesMayRunAsync()
        => Assert.True(MayRunAsync(Set(ShellIdList, HDrop, PreferredDropEffect), false, DropDataSource.Drag));

    [Fact]
    public void TheShellsOwnDataForFilesMayRunAsync()
    {
        // The drops and pastes the freeze was about: files dragged or copied from Explorer, or dragged out of the results.
        foreach (var source in new[] { DropDataSource.Drag, DropDataSource.Clipboard, DropDataSource.Own })
        {
            Assert.True(MayRunAsync(ExplorersFiles, false, source));
            Assert.True(MayRunAsync(RockPreviewsDragOut, false, source));
            Assert.True(MayRunAsync(ExplorersFolder, false, source));
        }
    }

    [Fact]
    public void AnItemListWithVirtualFilesMayRunAsync() // the shell's thread copies by the item list, not by FileContents
    {
        Assert.True(MayRunAsync(Set(ShellIdList, FileContents), false, DropDataSource.Drag));
        Assert.True(MayRunAsync(Set(ShellIdList, FileGroupDescriptorW), false, DropDataSource.Clipboard));
    }

    [Fact]
    public void VirtualFilesWithoutAnItemListStaySynchronous() // Outlook's attachments, a browser's download: served only while asked
    {
        foreach (var source in new[] { DropDataSource.Drag, DropDataSource.Clipboard, DropDataSource.Own })
        {
            Assert.False(MayRunAsync(Set(FileGroupDescriptorW, FileContents), false, source));
            Assert.False(MayRunAsync(Set(HDrop, FileGroupDescriptor), false, source));
            Assert.False(MayRunAsync(Set(FileContents), false, source));
        }
    }

    [Fact]
    public void ASourceThatAsksForAsyncMayRunAsyncEvenWithVirtualFiles()
    {
        Assert.True(MayRunAsync(Set(FileGroupDescriptorW, FileContents), true, DropDataSource.Drag));
        Assert.True(MayRunAsync(Set(HDrop), true, DropDataSource.Drag));
    }

    [Fact]
    public void RockPreviewsOwnDataMayRunAsync()
        => Assert.True(MayRunAsync(Set(HDrop), false, DropDataSource.Own));

    [Fact]
    public void ADraggedFileListAloneStaysSynchronous() // an archive tool's temporary files, gone once DoDragDrop returns
        => Assert.False(MayRunAsync(Set(HDrop), false, DropDataSource.Drag));

    [Fact]
    public void TheClipboardsFileListMayRunAsync() // Rock Preview's own Copy and Cut put a file list there
        => Assert.True(MayRunAsync(Set(HDrop, PreferredDropEffect), false, DropDataSource.Clipboard));

    [Fact]
    public void NoFilesStaySynchronous()
    {
        Assert.False(MayRunAsync(Set("CF_UNICODETEXT"), false, DropDataSource.Clipboard));
        Assert.False(MayRunAsync(Set(), false, DropDataSource.Drag));
        Assert.False(MayRunAsync(Set(PreferredDropEffect), false, DropDataSource.Drag));
    }

    [Fact]
    public void FormatNamesIgnoreCase()
    {
        // Registered clipboard format names are case-insensitive, whatever the set itself compares by.
        var ordinal = new HashSet<string>(StringComparer.Ordinal) { "shell idlist array" };
        Assert.True(MayRunAsync(ordinal, false, DropDataSource.Drag));
        var virtualFiles = new HashSet<string>(StringComparer.Ordinal) { "filegroupdescriptorw", "FILECONTENTS" };
        Assert.False(MayRunAsync(virtualFiles, false, DropDataSource.Drag));
        Assert.True(HasVirtualFiles(virtualFiles));
        var shellFiles = new HashSet<string>(StringComparer.Ordinal) { "SHELL IDLIST ARRAY", "filecontents" };
        Assert.True(MayRunAsync(shellFiles, false, DropDataSource.Drag));
    }

    [Fact]
    public void FilesAreAnItemListAFileListOrVirtualFiles()
    {
        Assert.True(HasFiles(Set(ShellIdList)));
        Assert.True(HasFiles(Set(HDrop)));
        Assert.True(HasFiles(Set(FileGroupDescriptorW, FileContents)));
        Assert.False(HasFiles(Set("CF_UNICODETEXT", "CF_DIB", PreferredDropEffect)));
        Assert.False(HasFiles(Set()));
    }

    // ---- when it has ended ----------------------------------------------------------------------------------------

    [Fact]
    public void PerformedDropEffectAfterStartIsTheEnd() => Assert.True(IsCompletion(startedAsync: true, onUiThreadInsideOwnDrop: false));

    [Fact]
    public void PerformedDropEffectBeforeStartIsNot() => Assert.False(IsCompletion(startedAsync: false, onUiThreadInsideOwnDrop: false));

    [Fact]
    public void PerformedDropEffectInsideOurOwnDropOnTheUiThreadIsNot()
        => Assert.False(IsCompletion(startedAsync: true, onUiThreadInsideOwnDrop: true));

    [Fact]
    public void PerformedDropEffectOnTheUiThreadOutsideOurDropIs() // a remote target of our drag out calls in on the UI thread
        => Assert.True(IsCompletion(startedAsync: true, onUiThreadInsideOwnDrop: false));

    [Fact]
    public void OnlyASourceThatAskedIsToldStartAndEnd()
    {
        Assert.True(ForwardsAsyncCalls(sourceCapable: true, sourceAsksAsync: true));
        Assert.False(ForwardsAsyncCalls(sourceCapable: true, sourceAsksAsync: false)); // the shell's own data objects
        Assert.False(ForwardsAsyncCalls(sourceCapable: false, sourceAsksAsync: false));
    }

    // ---- what the drag source is told -----------------------------------------------------------------------------

    [Fact]
    public void AMoveIsNeverReportedToASourceWhileTheShellStillCopies()
    {
        Assert.Equal(None, EffectForSource(Move, runningAsync: true, sourceAsksAsync: false));
        Assert.Equal(None, EffectForSource(Move | Copy, runningAsync: true, sourceAsksAsync: false));
    }

    [Fact]
    public void CopyIsReportedAsIs()
    {
        Assert.Equal(Copy, EffectForSource(Copy, runningAsync: true, sourceAsksAsync: false));
        Assert.Equal(Link, EffectForSource(Link, runningAsync: true, sourceAsksAsync: false));
    }

    [Fact]
    public void ASourceThatAskedIsToldTheMove() => Assert.Equal(Move, EffectForSource(Move, runningAsync: true, sourceAsksAsync: true));

    [Fact]
    public void ASynchronousMoveIsReportedAsIs() => Assert.Equal(Move, EffectForSource(Move, runningAsync: false, sourceAsksAsync: false));

    [Fact]
    public void NoneStaysNone()
    {
        Assert.Equal(None, EffectForSource(None, runningAsync: true, sourceAsksAsync: false));
        Assert.Equal(None, EffectForSource(None, runningAsync: false, sourceAsksAsync: true));
    }

    // ---- the effect a paste asks for ------------------------------------------------------------------------------

    [Fact]
    public void AbsentOrZeroCopies()
    {
        Assert.Equal(Copy, PasteEffect(null));
        Assert.Equal(Copy, PasteEffect(0));
    }

    [Fact]
    public void CutMoves() => Assert.Equal(Move, PasteEffect(2));

    [Fact]
    public void CopyOrCopyAndLinkCopies()
    {
        Assert.Equal(Copy, PasteEffect(1));
        Assert.Equal(Copy, PasteEffect(5)); // Explorer's and Rock Preview's Copy
    }

    [Fact]
    public void MoveAndCopyCopies() => Assert.Equal(Copy, PasteEffect(3));

    [Fact]
    public void MoveAndLinkMoves() => Assert.Equal(Move, PasteEffect(6));

    [Fact]
    public void LinkOnlyLinks() => Assert.Equal(Link, PasteEffect(4));

    [Fact]
    public void AnEffectWithNoneOfTheThreeCopies() => Assert.Equal(Copy, PasteEffect(unchecked((int)0x80000000))); // DROPEFFECT_SCROLL

    // ---- what follows a paste -------------------------------------------------------------------------------------

    [Fact]
    public void AMovedCutEmptiesTheClipboard()
        => Assert.True(EmptiesClipboardAfterPaste(Move, Move, 41u, 41u, sourceUntouched: false));

    [Fact]
    public void AClipboardChangedMeanwhileIsKept() => Assert.False(EmptiesClipboardAfterPaste(Move, Move, 41u, 42u, sourceUntouched: false));

    [Fact]
    public void ACopyNeverEmptiesIt()
    {
        Assert.False(EmptiesClipboardAfterPaste(Copy, Copy, 41u, 41u, sourceUntouched: false));
        Assert.False(EmptiesClipboardAfterPaste(Copy, Move, 41u, 41u, sourceUntouched: false));
    }

    [Fact]
    public void ACutTheShellDidntReportMovedKeepsIt()
    {
        Assert.False(EmptiesClipboardAfterPaste(Move, Copy, 41u, 41u, sourceUntouched: false));
        Assert.False(EmptiesClipboardAfterPaste(Move, null, 41u, 41u, sourceUntouched: false));
        Assert.False(EmptiesClipboardAfterPaste(Move, None, 41u, 41u, sourceUntouched: false));
    }

    [Fact]
    public void ACutThatMovedNothingKeepsIt()
    {
        // The shell reports MOVE for a cut cancelled before anything went and for one pasted into its own folder
        // (measured): the files still where they were tell those apart.
        Assert.False(EmptiesClipboardAfterPaste(Move, Move, 41u, 41u, sourceUntouched: true));
    }

    [Fact]
    public void NoClipboardNeverEmpties()
    {
        Assert.False(EmptiesClipboardAfterPaste(Move, Move, null, null, sourceUntouched: false));
        Assert.False(EmptiesClipboardAfterPaste(Move, Move, null, 41u, sourceUntouched: false));
    }

    // ---- the same cut pasted again while it is still being moved --------------------------------------------------

    [Fact]
    public void TheSameCutStillMovingIsRefused() => Assert.True(RepeatsARunningCut(Move, 7u, [7u, 9u]));

    [Fact]
    public void AnotherClipboardACopyOrNothingRunningIsNot()
    {
        Assert.False(RepeatsARunningCut(Move, 8u, [7u]));   // the clipboard changed since
        Assert.False(RepeatsARunningCut(Copy, 7u, [7u]));   // a copy may be pasted again, as in Explorer
        Assert.False(RepeatsARunningCut(Move, null, [7u])); // not from the clipboard
        Assert.False(RepeatsARunningCut(Move, 7u, []));
    }

    [Fact]
    public void ACutCountsAsMovingUntilTheShellSaysItEnded()
    {
        Assert.True(CutStillMoving(ended: false, sinceStartMs: 600_000, progressWindowShown: true)); // a long move
        Assert.True(CutStillMoving(ended: false, sinceStartMs: 300, progressWindowShown: false));    // before its window comes
        Assert.False(CutStillMoving(ended: true, sinceStartMs: 300, progressWindowShown: true));
    }

    [Fact]
    public void ACancelledCutStopsCountingOnceItsWindowHasGone() // the shell never says a cancelled one ended (measured)
    {
        Assert.True(CutStillMoving(ended: false, sinceStartMs: CutQuietMs - 1, progressWindowShown: false));
        Assert.False(CutStillMoving(ended: false, sinceStartMs: CutQuietMs, progressWindowShown: false));
    }
}
