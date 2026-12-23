using System.Diagnostics;
using System.Text;

namespace Anything.Core;

/// <summary>How reading one of the app's own files went (<see cref="SafeTextFile.Read"/>).</summary>
public enum TextFileState
{
    /// <summary>There is no such file: a first run.</summary>
    Missing,
    /// <summary>Read: the file itself or, where that one was blank or damaged, the copy kept beside it.</summary>
    Read,
    /// <summary>It couldn't be read, so what it holds isn't known: nothing may be saved over it.</summary>
    Unreadable,
}

/// <summary>
/// The small files that keep what the user chose and did (the settings, the run history). A read that fails is told apart
/// from a file that isn't there: taken for one, the next save replaced everything in the file with defaults. A save is on
/// the disk before it takes the file's place, and a copy of it stays beside the file as ".bak", read when the file is
/// blank or damaged. The copy is always the last save, never an older one: a history the user cleared isn't kept in it.
/// </summary>
public static class SafeTextFile
{
    /// <summary>Added to a file's name for the copy kept beside it.</summary>
    public const string BackupSuffix = ".bak";

    // A file another program holds (a backup, a virus scan) is free again in a moment: about a second of trying, or a
    // single try where that alone takes longer (a server that doesn't answer).
    const int Attempts = 10;
    static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(100), Longest = TimeSpan.FromSeconds(1);

    /// <summary>
    /// What <see cref="Read"/> found. <paramref name="Text"/> is the file's, or its ".bak"'s where the file is blank, damaged
    /// or can't be read; empty when neither has any. <paramref name="Problem"/>: why it couldn't be read, else null.
    /// </summary>
    public readonly record struct Result(TextFileState State, string Text, string? Problem);

    /// <summary>Reads <paramref name="path"/> (UTF-8). Never throws. <paramref name="sleep"/> waits between tries (the tests' own).</summary>
    public static Result Read(string path, Action? sleep = null)
    {
        var file = ReadOne(path, sleep);
        if (file.State == TextFileState.Missing || IsWhole(file.Text)) return file;
        var copy = ReadOne(path + BackupSuffix, sleep);
        return IsWhole(copy.Text) ? file with { Text = copy.Text } : file;
    }

    static Result ReadOne(string path, Action? sleep)
    {
        var trying = Stopwatch.StartNew();
        for (int attempt = 1; ; attempt++)
        {
            string problem;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file, Encoding.UTF8);
                return new(TextFileState.Read, reader.ReadToEnd(), null);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Windows says the same of a network drive that isn't connected yet as of a folder that was never made.
                if (Path.GetPathRoot(path) is not { Length: > 0 } root || Directory.Exists(root)) return new(TextFileState.Missing, "", null);
                problem = e.Message;
            }
            catch (Exception e) { problem = e.Message; }
            if (attempt >= Attempts || trying.Elapsed >= Longest) return new(TextFileState.Unreadable, "", problem);
            (sleep ?? (() => Thread.Sleep(Delay)))();
        }
    }

    /// <summary>
    /// Whether the text is a file as it was saved: not blank, and with no NUL in it, which is what a power cut leaves where a
    /// file's text hadn't reached the disk yet.
    /// </summary>
    static bool IsWhole(string text) => !string.IsNullOrWhiteSpace(text) && !text.Contains('\0');

    /// <summary>
    /// Saves <paramref name="text"/> as <paramref name="path"/> (UTF-8), and a copy beside it as ".bak". Throws when it can't,
    /// with the file as it was.
    /// </summary>
    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp = path + ".tmp";
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(new UTF8Encoding(false).GetBytes(text.Replace("\0", ""))); // a NUL would make it look damaged
            file.Flush(flushToDisk: true); // before it takes the file's name, or a power cut could leave that name with nothing in it
        }
        FileRetry.Run(() => File.Move(tmp, path, overwrite: true), attempts: 5, () => Thread.Sleep(50));
        // Only now, with the file itself whole on the disk: at every moment one of the two is.
        try { File.Copy(path, path + BackupSuffix, overwrite: true); }
        catch (Exception e) when (FileRetry.IsBusy(e)) { }
    }
}
