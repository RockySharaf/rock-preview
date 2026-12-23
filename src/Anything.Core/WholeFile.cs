namespace Anything.Core;

/// <summary>
/// A file written whole or not at all (an exported list): into a file beside it, which takes its place only once
/// everything is in it. Stopped or failed halfway, what was there before is still there, and nothing half written is.
/// </summary>
public static class WholeFile
{
    /// <summary>
    /// Has <paramref name="write"/> write <paramref name="path"/>. Throws what it throws, or
    /// <see cref="OperationCanceledException"/> when <paramref name="cancel"/> comes before the file is in place.
    /// </summary>
    public static void Write(string path, Action<Stream> write, CancellationToken cancel = default)
    {
        // One that can't be replaced (a list still open in Excel, a read-only file) is said now, not once all is written.
        if (File.Exists(path)) new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();
        // A name nothing else has, as two windows can export to the same file; short enough whatever the file is called.
        string name = Path.GetFileName(path);
        string unfinished = Path.Combine(Path.GetDirectoryName(path) ?? "", $"{(name.Length > 200 ? name[..200] : name)}.{Guid.NewGuid().ToString("N")[..8]}.tmp");
        try
        {
            using (var file = new FileStream(unfinished, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16)) write(file);
            cancel.ThrowIfCancellationRequested();
            File.Move(unfinished, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(unfinished); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the drive went away: nothing to tidy
            throw;
        }
    }
}
