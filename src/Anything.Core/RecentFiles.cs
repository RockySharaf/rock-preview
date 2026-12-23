using System.Text.RegularExpressions;

namespace Anything.Core;

/// <summary>
/// The files opened lately, as Home shows them in File Explorer: Windows' Recent folder (%AppData%\Microsoft\Windows\Recent)
/// holds a shortcut to each, newest first. Shown as thumbnails, they are found in the index by an exact filter.
/// </summary>
public static class RecentFiles
{
    /// <summary>How many of the newest are shown.</summary>
    public const int Limit = 80;

    /// <summary>
    /// The files the Recent folder's shortcuts point to, newest first, each once: files only (a folder opened lately is
    /// left out), and only those still there. <paramref name="resolve"/> reads a shortcut's target.
    /// </summary>
    public static List<string> Read(string recentFolder, Func<string, string?> resolve, Func<string, bool> fileExists, int limit = Limit)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<FileInfo> links;
        try
        {
            links = new DirectoryInfo(recentFolder).EnumerateFiles("*.lnk").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return result; }
        foreach (var link in links)
        {
            if (result.Count >= limit) break;
            string? target;
            try { target = resolve(link.FullName); }
            catch (Exception) { continue; }
            if (string.IsNullOrEmpty(target) || !Path.IsPathFullyQualified(target) || !seen.Add(target)) continue;
            if (fileExists(target)) result.Add(target);
        }
        return result;
    }

    /// <summary>
    /// The arguments that open <paramref name="folder"/> in Rock Preview (the taskbar's jump list): without -path a folder is
    /// text to search for. A drive's backslash is doubled, or Windows would take it and the closing quote for a quote.
    /// </summary>
    public static string OpenFolderArguments(string folder)
    {
        string trimmed = folder.TrimEnd('\\');
        return $"-path \"{(trimmed.EndsWith(':') ? trimmed + @"\\" : trimmed)}\"";
    }

    /// <summary>
    /// A filter for exactly these files (none: one that finds nothing), as three tests for the whole list rather than
    /// several for each file: one of their extensions, one of their whole names, one of their full paths. The search runs
    /// them in that order, so it works out a file's path only when its name is one of these. Regular expressions, which
    /// take no whole-word rule.
    /// </summary>
    public static string Filter(IReadOnlyList<string> paths)
    {
        // A quotation mark can't be in a file's name, and would end the filter's own quotes early.
        var files = paths.Where(p => !p.Contains('"')).ToList();
        if (files.Count == 0) return "file: !file:";
        var names = files.Select(p => Path.GetFileName(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return $"<{Extensions(names)}regex:nopath:\"{AnyOf(names)}\" regex:path:\"{AnyOf(files)}\">";
    }

    static string AnyOf(IEnumerable<string> texts) => "^(?:" + string.Join("|", texts.Select(Regex.Escape)) + ")$";

    /// <summary>
    /// "ext:" with the names' extensions as the index reads them (an empty one is a name without), or nothing when one
    /// can't be written there: ext: takes ";" as the next extension and drops spaces around one.
    /// </summary>
    static string Extensions(List<string> names)
    {
        var extensions = names.Select(ExtensionOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return extensions.Exists(e => e.Contains(';') || e != e.Trim()) ? "" : $"ext:\"{string.Join(';', extensions)}\" ";

        static string ExtensionOf(string name)
        {
            int dot = name.LastIndexOf('.');
            return dot <= 0 || dot == name.Length - 1 ? "" : name[(dot + 1)..];
        }
    }
}
