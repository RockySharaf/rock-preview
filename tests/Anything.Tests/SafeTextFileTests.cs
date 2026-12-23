using System.Text;
using Anything.Core;

namespace Anything.Tests;

/// <summary>
/// The settings and the run history: a file that can't be read right now is not a file that isn't there, a blank or damaged
/// one is read from its copy, and a save never leaves less than it found.
/// </summary>
public sealed class SafeTextFileTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("rock-safe-").FullName;
    string Ini => Path.Combine(_dir, "RockPreview.ini");
    string Copy => Ini + SafeTextFile.BackupSuffix;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    static SafeTextFile.Result Read(string path) => SafeTextFile.Read(path, sleep: () => { });

    static FileStream Hold(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public void A_file_that_isnt_there_is_missing_even_beside_an_old_copy()
    {
        Assert.Equal(TextFileState.Missing, Read(Ini).State);
        Assert.Equal(TextFileState.Missing, Read(Path.Combine(_dir, "no such folder", "a.ini")).State);

        // Deleting the settings starts them afresh: the copy doesn't bring them back.
        File.WriteAllText(Copy, "theme=dark\r\n");
        var read = Read(Ini);
        Assert.Equal((TextFileState.Missing, ""), (read.State, read.Text));
    }

    [Fact]
    public void A_file_another_program_holds_is_tried_again_and_read_once_it_is_free()
    {
        File.WriteAllText(Ini, "theme=dark\r\n");
        var holder = Hold(Ini);
        int waits = 0;
        var read = SafeTextFile.Read(Ini, sleep: () => { if (++waits == 3) holder.Dispose(); });
        Assert.Equal((TextFileState.Read, "theme=dark\r\n", 3), (read.State, read.Text, waits));
        Assert.Null(read.Problem);
    }

    [Fact]
    public void One_held_all_along_is_unreadable_never_missing_and_gives_what_its_copy_holds()
    {
        File.WriteAllText(Ini, "theme=dark\r\n");
        using (Hold(Ini))
        {
            var read = Read(Ini);
            Assert.Equal((TextFileState.Unreadable, ""), (read.State, read.Text));
            Assert.Contains(Ini, read.Problem);

            File.WriteAllText(Copy, "theme=system\r\n");
            read = Read(Ini);
            Assert.Equal((TextFileState.Unreadable, "theme=system\r\n"), (read.State, read.Text));
            Assert.NotNull(read.Problem);
        }
    }

    [Fact]
    public void A_drive_that_isnt_connected_is_not_an_empty_settings_folder()
    {
        char free = Enumerable.Range('D', 23).Select(c => (char)c).LastOrDefault(c => !Directory.Exists(c + @":\"));
        if (free == default) return; // every letter is taken on this PC
        Assert.Equal(TextFileState.Unreadable, Read(free + @":\Rock Preview\RockPreview.ini").State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r\n  \r\n")]
    [InlineData("\0\0\0\0\0\0\0\0")] // what a power cut can leave
    [InlineData("theme=dark\r\n\0\0\0\0")]
    public void A_blank_or_damaged_file_is_read_from_its_copy(string left)
    {
        File.WriteAllText(Ini, left);
        File.WriteAllText(Copy, "theme=dark\r\nzoom=2\r\n");
        var read = Read(Ini);
        Assert.Equal((TextFileState.Read, "theme=dark\r\nzoom=2\r\n"), (read.State, read.Text));
    }

    [Fact]
    public void A_damaged_file_with_no_copy_gives_what_is_left_of_it()
    {
        File.WriteAllText(Ini, "theme=dark\r\n\0\0");
        Assert.Equal("theme=dark\r\n\0\0", Read(Ini).Text);
        File.WriteAllText(Copy, "\0\0\0");
        Assert.Equal("theme=dark\r\n\0\0", Read(Ini).Text);
    }

    [Fact]
    public void A_save_leaves_the_file_and_the_same_copy_and_nothing_else()
    {
        string ini = Path.Combine(_dir, "sub", "RockPreview.ini");
        SafeTextFile.Write(ini, "search1=first\r\n");
        SafeTextFile.Write(ini, "name=\u00e9t\u00e9\r\n");
        Assert.Equal("name=\u00e9t\u00e9\r\n", File.ReadAllText(ini, Encoding.UTF8));
        Assert.NotEqual(0xEF, File.ReadAllBytes(ini)[0]); // no byte order mark, as before
        // The copy is this save, not the one before: what the user cleared isn't kept in it.
        Assert.Equal(File.ReadAllBytes(ini), File.ReadAllBytes(ini + SafeTextFile.BackupSuffix));
        Assert.Equal(["RockPreview.ini", "RockPreview.ini.bak"], Directory.GetFiles(Path.GetDirectoryName(ini)!).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void A_save_that_cant_replace_the_file_leaves_it_whole()
    {
        SafeTextFile.Write(Ini, "theme=dark\r\n");
        using (Hold(Ini))
            Assert.ThrowsAny<Exception>(() => SafeTextFile.Write(Ini, "theme=light\r\n"));
        Assert.Equal("theme=dark\r\n", File.ReadAllText(Ini));
        Assert.Equal("theme=dark\r\n", File.ReadAllText(Copy));
    }

    [Fact]
    public void A_character_that_would_make_it_look_damaged_isnt_saved()
    {
        SafeTextFile.Write(Ini, "search1=a\0b\r\n");
        Assert.Equal("search1=ab\r\n", Read(Ini).Text);
    }

    [Fact]
    public void A_run_history_that_couldnt_be_read_is_never_saved_over()
    {
        string csv = Path.Combine(_dir, "Run History.csv"), other = Path.Combine(_dir, "other.csv");
        var before = new RunHistory();
        before.Set(@"C:\a.txt", 12, 100);
        before.Save(csv);
        byte[] was = File.ReadAllBytes(csv);

        var history = new RunHistory();
        using (Hold(csv)) history.Load(csv);
        Assert.NotNull(history.LoadProblem);
        Assert.Equal(12, history.Get(@"C:\a.txt").Count); // from the copy
        File.Delete(csv + SafeTextFile.BackupSuffix);
        using (Hold(csv)) history.Load(csv);
        Assert.Equal(0, history.Count);

        history.Increment(@"C:\b.txt", 200);
        history.Save(csv); // free again by now, and still not replaced by a history that lacks what it holds
        Assert.Equal(was, File.ReadAllBytes(csv));
        history.Save(other);
        Assert.True(File.Exists(other));

        history.Load(csv);
        Assert.Null(history.LoadProblem);
        history.Increment(@"C:\a.txt", 300);
        history.Save(csv);
        var again = new RunHistory();
        again.Load(csv);
        Assert.Equal(new RunHistory.Entry(13, 300), again.Get(@"C:\a.txt"));
    }

    [Fact]
    public void A_cleared_run_history_isnt_kept_in_the_copy()
    {
        string csv = Path.Combine(_dir, "Run History.csv");
        var history = new RunHistory();
        history.Set(@"C:\private.txt", 3, 100);
        history.Save(csv);
        history.Clear();
        history.Save(csv);
        Assert.DoesNotContain("private", File.ReadAllText(csv + SafeTextFile.BackupSuffix));
    }
}
