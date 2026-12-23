using System.Security.Principal;
using Anything.Core.Content;
using Anything.Core.Thumbs;

namespace Anything;

/// <summary>Setup's side of search inside files: the choice made in the setup window, written into the user's settings.</summary>
internal static partial class Setup
{
    /// <summary>-content's value (names, documents or pictures); null for anything else, which leaves the choice alone.</summary>
    static ContentMode? ParseContentMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "names" => ContentMode.NamesOnly,
        "documents" => ContentMode.Documents,
        "pictures" => ContentMode.DocumentsAndPictures,
        _ => null,
    };

    /// <summary>The choice this user made before (an update shows it), or null when none was ever made.</summary>
    public static ContentMode? ContentModeOfUser()
    {
        try
        {
            var content = AppSettings.Load(AppSettings.DefaultPath(demo: false)).Content;
            return content.ModeExplicit ? content.Mode : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// The folders this user searches inside (My folders while used, and the folders added) that their name index doesn't
    /// hold under their settings, so nothing in them is read inside: the check Settings › Indexing makes, without its drive
    /// list (ContentEstimator.FoldersNotSearchedByName: the drive switches by each drive's kind, not hidden folders, links
    /// or mounted volumes). Empty when there are none or the settings can't be read (a new install's defaults search every
    /// drive by name).
    /// </summary>
    public static IReadOnlyList<string> ContentFoldersNotSearchedByName()
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath(demo: false));
            return ContentEstimator.FoldersNotSearchedByName(settings.Content, settings.Index);
        }
        catch (Exception) { return []; }
    }

    /// <summary>
    /// The size of this user's text index on disk (0 when there is none), for "Choosing this deletes …": whatever choice
    /// was made, also one kept from before with no choice made. It lists a folder that may be on a share: call it off the
    /// UI thread.
    /// </summary>
    public static long ContentIndexBytesOfUser()
    {
        try
        {
            return IndexFolder(AppSettings.Load(AppSettings.DefaultPath(demo: false)).ContentFolder) is { } folder
                ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
                : 0;
        }
        catch (Exception) { return 0; }
    }

    /// <summary>The folder when it holds a text index (a manifest or segments), else null: never another folder called Content.</summary>
    static string? IndexFolder(string folder) => ContentServices.HoldsIndex(folder) ? folder : null;

    /// <summary>The Windows account this process runs as (its SID), or null.</summary>
    public static string? CurrentUserSid()
    {
        try { return WindowsIdentity.GetCurrent().User?.Value; }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Writes the choice into the user's settings (after the running copy closed, so its exit doesn't overwrite it), and
    /// marks the in-app offer answered. Always this account's own settings: an elevated copy leaves them to the copy
    /// without rights that waits for it (InstallForEveryone).
    /// </summary>
    static void SetContentMode(ContentMode mode)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath(demo: false));
            settings.Content.Mode = mode;
            settings.Content.ModeExplicit = true; // names chosen here deletes an index left on disk, at the app's next start
            settings.ContentAsked = true;
            settings.Save();
        }
        catch (Exception ex) { Log(ex); }
    }

    /// <summary>
    /// Uninstall's "delete my settings and search index": the text index wherever the database was moved, then this
    /// account's roaming and local data folders ("Rock Preview").
    /// </summary>
    static void DeleteUserData()
    {
        DeleteContentIndex(); // first: where it is comes from the settings deleted next
        foreach (var data in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
            TryDeleteTree(Path.Combine(Environment.GetFolderPath(data), DataFolderName));
    }

    /// <summary>
    /// The user's text index (its Content folder) and their moved database itself, which lists every file name on the PC.
    /// Only the text index's own files are deleted (the folder too once nothing else is left in it), never anything else
    /// in a folder that happens to be called Content, and only a database file of ours.
    /// </summary>
    static void DeleteContentIndex()
    {
        AppSettings settings;
        try { settings = AppSettings.Load(AppSettings.DefaultPath(demo: false)); }
        catch (Exception ex) { Log(ex); return; }
        string db = settings.Index.DatabasePath;
        try
        {
            if (IndexFolder(ContentServices.FolderFor(db)) is { } folder) ContentServices.DeleteIndexFiles(folder);
        }
        catch (Exception ex) { Log(ex); }
        // The saved thumbnails ("Instant thumbnails"): beside the database, and in the place the user chose for them. A
        // store folder goes only when it holds nothing but the store's own files (RemoveFolder leaves anything else alone).
        // Folders an earlier turn-off or move couldn't remove go too.
        foreach (var folder in new[] { ThumbStore.FolderFor(db),
                     settings.ThumbnailStorePath.Length > 0 ? ThumbOption.StoreFolder(db, settings.ThumbnailStorePath) : null }
                     .Concat(settings.ThumbnailStoreLeftovers))
        {
            if (folder is null) continue;
            var removal = ThumbStore.RemoveFolder(folder);
            if (removal is StoreRemoval.Failed or StoreRemoval.LeftAlone) Log(new IOException($"Saved thumbnails left in place ({removal})"));
        }
        // The default database is in the data folder the uninstall deletes next.
        if (db.Length == 0 || AppSettings.SamePath(db, new Anything.Core.IndexSettings().DatabasePath)) return;
        foreach (var file in new[] { db, db + ".tmp" })
        {
            try
            {
                if (IsNameDatabase(file)) File.Delete(file);
            }
            catch (Exception ex) { Log(ex); }
        }
    }

    /// <summary>The file exists and is a name database (it starts with the database's magic), or an empty one left by a crash.</summary>
    static bool IsNameDatabase(string file)
    {
        try
        {
            if (!File.Exists(file)) return false;
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0) return file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
            Span<byte> head = stackalloc byte[8];
            return fs.ReadAtLeast(head, 8, throwOnEndOfStream: false) == 8 && head.SequenceEqual("ANYTHGDB"u8);
        }
        catch (Exception) { return false; }
    }
}
