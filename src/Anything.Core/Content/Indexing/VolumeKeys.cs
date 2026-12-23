using Anything.Core.Indexing;

namespace Anything.Core.Content.Indexing;

/// <summary>
/// Root name → volume key, relative prefix and display root (GetVolumeNameForVolumeMountPoint, WNetGetConnection);
/// resolved and cached per root entry on the follower, never on demand for a search or a snippet. Keys: "vol:{GUID}" for a
/// local volume, "unc:\\SERVER\SHARE" for a share or a mapped letter, "path:&lt;UPPER ROOT&gt;" when Windows can't tell.
/// </summary>
internal static class VolumeKeys
{
    /// <summary>The key of the volume holding a root (or any path below one), the path below the volume, and how to show the volume.</summary>
    public static (string Key, string RelativePrefix, string DisplayRoot) For(string rootName)
    {
        string path = Clean(rootName);
        try
        {
            if (TryUnc(path, out var unc)) return unc;
            if (path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]))
            {
                string letter = char.ToUpperInvariant(path[0]) + ":";
                string rest = path.Length > 2 ? path[2..].Trim('\\') : "";
                var kind = Drives.KindOf(letter + "\\");
                if (kind is DriveKind.Network or DriveKind.Unknown)
                {
                    // A mapped letter: the share's own key, so Z:\a and \\nas\jobs\a are the same document. Windows still
                    // knows the share of a remembered letter that isn't there now (it wasn't reached at sign-in).
                    if (ContentNative.MappedTarget(letter) is { } target && TryUnc(Clean(target), out var mapped))
                        return (mapped.Key, Join(mapped.RelativePrefix, rest), letter + "\\");
                    if (kind == DriveKind.Network) return Fallback(letter, rest);
                }
                string full = rest.Length == 0 ? letter + "\\" : letter + "\\" + rest;
                string mount = ContentNative.VolumePathOf(full.EndsWith('\\') ? full : full + "\\") ?? letter + "\\";
                if (!mount.EndsWith('\\')) mount += "\\";
                string below = full.Length > mount.Length && full.StartsWith(mount, StringComparison.OrdinalIgnoreCase)
                    ? full[mount.Length..].Trim('\\')
                    : string.Equals(full.TrimEnd('\\'), mount.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? "" : rest;
                if (ContentNative.VolumeNameOf(mount) is { } volume && GuidOf(volume) is { } guid)
                    return ("vol:" + guid, below, mount);
                return Fallback(mount.TrimEnd('\\'), below);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        return ("path:" + path.ToUpperInvariant(), "", path);
    }

    /// <summary>The key, prefix and display root of a UNC path ("\\server\share\sub" → "unc:\\SERVER\SHARE", "sub"); no network access.</summary>
    internal static bool TryUnc(string path, out (string Key, string RelativePrefix, string DisplayRoot) result)
    {
        result = default;
        if (!path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return false;
        var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        string server = parts[0], share = parts[1];
        result = ("unc:\\\\" + server.ToUpperInvariant() + "\\" + share.ToUpperInvariant(), string.Join('\\', parts.Skip(2)),
            "\\\\" + server + "\\" + share);
        return true;
    }

    /// <summary>"{GUID}" from "\\?\Volume{GUID}\", upper case; null when it isn't that form.</summary>
    internal static string? GuidOf(string volumeName)
    {
        int open = volumeName.IndexOf('{'), close = volumeName.IndexOf('}');
        if (open < 0 || close <= open) return null;
        var g = volumeName.AsSpan(open, close - open + 1);
        return Guid.TryParse(g, out _) ? g.ToString().ToUpperInvariant() : null;
    }

    /// <summary>Forward slashes as backslashes, quotes and the \\?\ prefix gone, no trailing separator (drive roots as "C:").</summary>
    internal static string Clean(string path)
    {
        string p = path.Trim().Trim('"').Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal) && p.Length >= 6 && p[5] == ':') p = p[4..];
        return p.TrimEnd('\\');
    }

    static (string, string, string) Fallback(string root, string below) => ("path:" + root.ToUpperInvariant(), below, root + "\\");

    /// <summary>
    /// What the key of a drive letter's entry in the store's volume table starts with ("letter:S:"): not a volume, but the
    /// folder or share the letter showed last, kept as its display root.
    /// </summary>
    internal const string Letter = "letter:";

    /// <summary>
    /// The drive letters there are now, with the folder a SUBST one shows and the share a mapped one stands for
    /// (<paramref name="shares"/>). Asks Windows about the letters only, never a drive or a server.
    /// </summary>
    internal static List<DriveEntry> Letters(bool shares)
    {
        var letters = new List<DriveEntry>();
        try
        {
            uint mask = Drives.LetterMask();
            for (int i = 0; i < 26; i++)
            {
                if ((mask & (1u << i)) == 0) continue;
                string letter = (char)('A' + i) + ":";
                var kind = Drives.KindOf(letter);
                string? share = shares && kind == DriveKind.Network ? ContentNative.MappedTarget(letter) : null;
                letters.Add(new DriveEntry(letter + "\\", kind, "", "", IsReady: true, share, Drives.SubstTargetOf(letter)));
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        return letters;
    }

    static string Join(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + "\\" + b;
}

/// <summary>One root as the follower knows it: a name with the volume it stood for, and its place in the scope.</summary>
internal sealed class RootInfo
{
    /// <summary>The root entry's name in the index ("C:", "D:\Data", "\\server\share").</summary>
    public required string Name { get; init; }
    /// <summary>The volume key ("vol:{GUID}", "unc:\\SERVER\SHARE", "path:X:").</summary>
    public required string Key { get; init; }
    /// <summary>The root's path below its volume ("" for a drive root).</summary>
    public required string Prefix { get; init; }
    /// <summary>How the volume is shown ("C:\", "\\server\share").</summary>
    public required string Display { get; init; }
    /// <summary>The volume's index in the store's volume table.</summary>
    public ushort Volume { get; set; }
    /// <summary>A network drive or share (the network lane reads it, at most 8 MB/s).</summary>
    public required bool Network { get; init; }
    /// <summary>The key state of the root folder itself (the volume key chained over the prefix).</summary>
    public ulong State { get; set; }
    /// <summary>The root folder's scope verdict.</summary>
    public FolderVerdict Verdict { get; set; }
    /// <summary>The share the throttle and back-off are kept for (the volume key).</summary>
    public string Share => Key;
}

/// <summary>
/// The roots the follower has seen, with their volume keys resolved once per root entry of the index and cached:
/// VolumeKeys calls Win32 only here, on the follower thread, outside the index lock. Per entry, not per name: a drive that
/// comes back is a new entry, and by then its letter may be another drive's (the next USB stick, another share mapped to
/// it). Slots, one for each name and volume, never move, so folder memos can keep a slot number; entries are ids of one
/// index generation (<see cref="Remap"/>, <see cref="ForgetEntries"/>).
/// </summary>
internal sealed class RootTable
{
    readonly List<RootInfo> _list = [];
    readonly Dictionary<string, int> _byName = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, int> _entries = [];
    RootSnapshot _snapshot = RootSnapshot.Empty;

    /// <summary>A root by slot.</summary>
    public RootInfo this[int slot] => _list[slot];

    /// <summary>The slots the root names stand for now, one for each name (not the drives that had a letter before).</summary>
    public IReadOnlyCollection<int> Slots => _byName.Values;

    /// <summary>The slot of a root entry of the index under the name it has now; -1 when not resolved yet.</summary>
    public int SlotOf(int rootId, string name)
        => _entries.TryGetValue(rootId, out int slot) && string.Equals(_list[slot].Name, name, StringComparison.OrdinalIgnoreCase) ? slot : -1;

    /// <summary>Whether a root entry stood for the slot when last looked at: not once it goes by another name (a share by its letter).</summary>
    public bool HasEntry(int slot) => _entries.ContainsValue(slot);

    /// <summary>
    /// Resolves root entries not known yet (Win32, outside the index lock): their volume keys, the store's volume indexes and
    /// the scope verdicts. Returns whether a name stands for a root it didn't stand for before.
    /// </summary>
    public bool Add(IEnumerable<KeyValuePair<int, string>> entries, Func<string, (string Key, string RelativePrefix, string DisplayRoot)> resolve,
        Func<string, string, ushort> volumeIndex, ContentScope scope)
    {
        bool changed = false;
        foreach (var (id, name) in entries)
        {
            if (SlotOf(id, name) >= 0) continue;
            var (key, prefix, display) = resolve(name);
            int slot = _list.FindIndex(r => r.Key == key && r.Prefix == prefix && r.Display == display && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
            if (slot < 0)
            {
                slot = _list.Count;
                _list.Add(new RootInfo
                {
                    Name = name,
                    Key = key,
                    Prefix = prefix,
                    Display = display,
                    Network = key.StartsWith("unc:", StringComparison.OrdinalIgnoreCase) || IsNetworkLetter(display),
                });
            }
            _entries[id] = slot;
            if (_byName.TryGetValue(name, out int was) && was == slot) continue;
            var info = _list[slot];
            info.Volume = volumeIndex(key, display);
            info.Verdict = scope.RootVerdict(key, prefix, display, out ulong state);
            info.State = state;
            _byName[name] = slot;
            changed = true;
        }
        if (changed) Publish();
        return changed;
    }

    /// <summary>The index was compacted: its root entries go by their new ids.</summary>
    public void Remap(int[] remap)
    {
        var entries = _entries.ToArray();
        _entries.Clear();
        foreach (var (id, slot) in entries)
            if ((uint)id < (uint)remap.Length && remap[id] >= 0) _entries[remap[id]] = slot;
    }

    /// <summary>The ids are of another generation now (a Clear): every root entry is resolved again.</summary>
    public void ForgetEntries() => _entries.Clear();

    /// <summary>A mapped drive letter ("Z:\") whose share couldn't be named: still read on the network lane.</summary>
    static bool IsNetworkLetter(string display)
    {
        if (display.Length < 2 || display[1] != ':' || !char.IsAsciiLetter(display[0])) return false;
        try { return Anything.Core.Indexing.Drives.KindOf(display[..2] + "\\") == DriveKind.Network; }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    /// <summary>Judges every root again for a new scope (the keys don't change).</summary>
    public void Rescope(ContentScope scope)
    {
        foreach (var r in _list)
        {
            r.Verdict = scope.RootVerdict(r.Key, r.Prefix, r.Display, out ulong state);
            r.State = state;
        }
        Publish();
    }

    /// <summary>A new store (Rebuild): volume indexes are asked for again.</summary>
    public void Revolume(Func<string, string, ushort> volumeIndex)
    {
        foreach (var r in _list) r.Volume = volumeIndex(r.Key, r.Display);
        Publish();
    }

    /// <summary>An immutable copy for other threads (path → key for GetStatus and GetSnippet, never calling Win32).</summary>
    public RootSnapshot Snapshot => Volatile.Read(ref _snapshot);

    void Publish() => Volatile.Write(ref _snapshot, new RootSnapshot([.. _byName.Values.Select(s => _list[s]).Select(r => (r.Name, r.Key, r.Prefix, r.Display, r.Volume))]));
}

/// <summary>The roots at one moment, longest name first, for turning a full path into a document key on any thread.</summary>
internal sealed class RootSnapshot
{
    readonly (string Name, string Key, string Prefix, string Display, ushort Volume)[] _roots;

    /// <summary>No roots.</summary>
    public static RootSnapshot Empty { get; } = new([]);

    /// <summary>A snapshot of these roots.</summary>
    public RootSnapshot((string Name, string Key, string Prefix, string Display, ushort Volume)[] roots)
        => _roots = [.. roots.OrderByDescending(r => r.Name.Length)];

    /// <summary>Roots in the snapshot.</summary>
    public int Count => _roots.Length;

    /// <summary>The roots' names ("C:", "D:\Data", "\\server\share").</summary>
    public IEnumerable<string> Names => _roots.Select(r => r.Name);

    /// <summary>
    /// The volume key and volume-relative path of a full path through the root holding it (the longest root name that is a
    /// path prefix); false when no known root holds it.
    /// </summary>
    public bool TryResolve(string fullPath, out string volumeKey, out string relativePath, out ushort volume, out string display)
    {
        string path = VolumeKeys.Clean(fullPath);
        foreach (var r in _roots)
        {
            if (!path.StartsWith(r.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (path.Length != r.Name.Length && path[r.Name.Length] != '\\') continue;
            string below = path.Length > r.Name.Length ? path[(r.Name.Length + 1)..] : "";
            volumeKey = r.Key;
            relativePath = r.Prefix.Length == 0 ? below : below.Length == 0 ? r.Prefix : r.Prefix + "\\" + below;
            volume = r.Volume;
            display = r.Display;
            return true;
        }
        volumeKey = relativePath = display = "";
        volume = 0;
        return false;
    }

    /// <summary>The volume key and the path below the volume of a folder (scope building); null when no root holds it.</summary>
    public (string Key, string Prefix)? Resolve(string folder)
        => TryResolve(folder, out var key, out var rel, out _, out _) ? (key, rel) : null;

    /// <summary>Whether a known root lies below a folder ("E:" while "E:\Data" is a root): a listing of it can hold its files.</summary>
    public bool HoldsRootBelow(string folder)
    {
        string path = VolumeKeys.Clean(folder);
        foreach (var r in _roots)
            if (r.Name.Length > path.Length + 1 && r.Name[path.Length] == '\\' && r.Name.StartsWith(path, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The document key of a full path; false when no known root holds it.</summary>
    public bool TryKeyOf(string fullPath, out ulong key, out string volumeKey, out string relativePath, out string display)
    {
        key = 0;
        if (!TryResolve(fullPath, out volumeKey, out relativePath, out _, out display)) return false;
        key = ContentKeys.Of(volumeKey, relativePath);
        return true;
    }
}
