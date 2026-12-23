using Anything.Core.Indexing;

namespace Anything.Core.Content.Indexing;

/// <summary>
/// The names the folders searched inside and left out go by. The name index has a folder's files under one name, where
/// Settings may have the folder under another: by a SUBST letter ("S:\Jobs" for C:\Work\Jobs), or by a way that leads
/// through a junction or a symbolic link (Documents, moved to another drive). The other way round too: the folder searched
/// by name can have been picked by the letter, and the one searched inside by where it is. So a folder counts under every
/// name it has. Reads links on local drives only, never a share.
/// </summary>
internal sealed class FolderNames
{
    readonly IReadOnlyList<DriveEntry> _letters;
    readonly Func<string, FileAttributes?>? _attributesOf;
    readonly Func<string, string?>? _linkTargetOf;
    readonly List<(string Root, List<string> Names)> _roots = [];

    /// <param name="letters">The drive letters, with the folder a SUBST one shows and the share a mapped one stands for.</param>
    /// <param name="roots">The name index's roots ("C:", "D:\Data", "\\nas\jobs").</param>
    /// <param name="linkTargetOf">Where a junction or symbolic link points, null for any other folder (tests); null reads the disk.</param>
    public FolderNames(IReadOnlyList<DriveEntry> letters, IEnumerable<string> roots, Func<string, string?>? linkTargetOf = null)
    {
        _letters = letters;
        _linkTargetOf = linkTargetOf;
        if (linkTargetOf != null)
            _attributesOf = p => linkTargetOf(p) == null ? FileAttributes.Directory : FileAttributes.Directory | FileAttributes.ReparsePoint;
        foreach (var root in roots)
            if (Names(root) is { Count: > 1 } names) _roots.Add((root.TrimEnd('\\'), names));
    }

    List<string> Names(string folder) => IndexPlan.Names(_letters, folder, _attributesOf, _linkTargetOf);

    /// <summary>The folder as it is written, then its other names, each once.</summary>
    public IReadOnlyList<string> Of(string folder)
    {
        var names = new List<string> { folder };
        void Add(string name)
        {
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
        }
        foreach (var name in Names(folder)) Add(name);
        // A root that goes by another name itself: the folder below it, or the whole root when the folder is above it.
        foreach (var name in names.ToArray())
            foreach (var (root, others) in _roots)
                foreach (var other in others)
                    if (ContentSettings.IsInside(name, other)) Add(root + name[other.TrimEnd('\\').Length..]);
                    else if (ContentSettings.IsInside(other, name)) Add(root);
        return names;
    }

    /// <summary>
    /// A rule with wildcards under every name of the folder it starts with: "S:\Jobs\*\Private" is "C:\Work\Jobs\*\Private" too.
    /// </summary>
    public static IEnumerable<string> OfRule(string rule, Func<string, IReadOnlyList<string>> namesOf)
    {
        string r = rule.Replace('/', '\\');
        int cut = r.LastIndexOf('\\', r.IndexOfAny(['*', '?']));
        if (cut <= 0) return [rule]; // starts with the wildcard
        return namesOf(r[..cut]).Select((name, i) => i == 0 ? rule : name.TrimEnd('\\') + r[cut..]);
    }
}
