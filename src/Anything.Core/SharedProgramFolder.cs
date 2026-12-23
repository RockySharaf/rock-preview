using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace Anything.Core;

/// <summary>
/// The folder of an install for everyone. Every account on the PC runs the program in it, some as administrator, so only
/// administrators may change what is there. In Program Files that is so already; a folder anywhere else gets permissions
/// of its own instead of the drive's.
/// </summary>
public static partial class SharedProgramFolder
{
    const string Link = "That folder is a link to another one. Choose the folder itself, or one in Program Files.";
    const string Unprotected = "That drive can't protect the program from changes by other people. Choose a folder in Program Files.";

    /// <summary>
    /// Why a program for everyone can't go into <paramref name="folder"/>, in a line for the setup window, or null. It only
    /// looks, so it can be said before Windows is asked for permission. An install that is there already (<paramref
    /// name="installedThere"/>) is never turned away: updating it makes nothing worse, and leaving it old would.
    /// </summary>
    public static string? Problem(string folder, bool installedThere) => Problem(folder, installedThere, Administrators);

    /// <summary>
    /// Makes the folder if it isn't there, with only administrators able to change it: a new one gets permissions of its own
    /// from the start, and so does one that holds nothing but this program. A folder with anybody else's files keeps its
    /// permissions: it is refused, unless the program is installed there already. Needs administrator. Throws <see
    /// cref="InvalidOperationException"/> with a line for the user.
    /// </summary>
    public static void Prepare(string folder, bool installedThere) => Prepare(folder, installedThere, Administrators);

    /// <summary>
    /// (The tests, which don't run as administrator, name their own account in place of <paramref name="administrators"/>, and
    /// a folder that stands for the drive in <paramref name="root"/>.)
    /// </summary>
    internal static string? Problem(string folder, bool installedThere, SecurityIdentifier administrators, string? root = null)
    {
        if (installedThere) return null;
        try
        {
            if (!IsInProgramFiles(folder))
            {
                if (!KeepsPermissions(folder)) return Unprotected;
                if (ChangeableAbove(folder, administrators, root) is { } above) return Changeable(above);
            }
            var dir = new DirectoryInfo(folder);
            if (!dir.Exists) return null;
            if (dir.LinkTarget is not null) return Link;
            return OthersCanChange(Permissions(dir), administrators) && !HoldsOnlyOurs(dir) ? Changeable(folder) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; } // the install itself will tell
    }

    static string Changeable(string folder) => $"Other people can change {folder}. For everyone on this PC, choose a folder in Program Files.";

    internal static void Prepare(string folder, bool installedThere, SecurityIdentifier administrators, string? root = null)
    {
        if (Problem(folder, installedThere, administrators, root) is { } problem) throw new InvalidOperationException(problem);
        var dir = new DirectoryInfo(folder);
        bool made = !dir.Exists;
        if (made && IsInProgramFiles(folder)) { dir.Create(); return; } // administrators only, as Windows set it up
        if (made) OnlyAdministratorsChange(administrators).CreateDirectory(folder); // and any folder above it that is made for it
        else
        {
            if (!OthersCanChange(Permissions(dir), administrators)) return;
            if (dir.LinkTarget is not null || !HoldsOnlyOurs(dir)) return; // an update: as it is
            try { dir.SetAccessControl(OnlyAdministratorsChange(administrators)); }
            catch (Exception e) when (installedThere && e is IOException or UnauthorizedAccessException) { return; }
        }
        // Asked for isn't had: a drive can take permissions and drop them, and somebody could have made the folder a moment
        // before, and still own it.
        if (installedThere || !OthersCanChange(Permissions(dir), administrators)) return;
        if (made) { try { dir.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        throw new InvalidOperationException(Unprotected);
    }

    /// <summary>
    /// The folder above <paramref name="folder"/> that somebody else could rename, or rename what is in it, or null: another
    /// folder of the same name could then take its place, with another program in it. Ones that aren't there yet are made
    /// with the folder, as protected as it is.
    /// </summary>
    static string? ChangeableAbove(string folder, SecurityIdentifier administrators, string? root)
    {
        for (var above = new DirectoryInfo(folder).Parent; above is not null; above = above.Parent)
        {
            bool top = above.Parent is null || string.Equals(above.FullName, root, StringComparison.OrdinalIgnoreCase); // a drive has no name to change
            int rights = (int)(FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | GenericAll
                | (top ? 0 : (int)FileSystemRights.Delete);
            if (above.Exists && (above.LinkTarget is not null || OthersCan(rights, Permissions(above), administrators, inside: false))) return above.FullName;
            if (top) break;
        }
        return null;
    }

    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    static DirectorySecurity Permissions(DirectoryInfo dir) => dir.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);

    /// <summary>Administrators and SYSTEM may do anything, everybody else may read and run; nothing comes from the folder above.</summary>
    internal static DirectorySecurity OnlyAdministratorsChange(SecurityIdentifier administrators)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        void Allow(SecurityIdentifier who, FileSystemRights what) => security.AddAccessRule(new FileSystemAccessRule(who, what,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(administrators, FileSystemRights.FullControl);
        Allow(new(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        Allow(new(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
        security.SetOwner(administrators); // whoever owns a folder can change its permissions back
        return security;
    }

    const int GenericWrite = 0x40000000, GenericAll = 0x10000000;

    /// <summary>Whether anybody but administrators and Windows itself can change, rename or take over the folder, or what is or will be in it.</summary>
    internal static bool OthersCanChange(FileSystemSecurity security, SecurityIdentifier administrators)
        => OthersCan((int)(FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | GenericWrite | GenericAll, security, administrators, inside: true);

    /// <summary>
    /// Whether anybody but administrators and Windows itself owns the folder (an owner can change its permissions) or has one
    /// of <paramref name="rights"/> on it; with <paramref name="inside"/>, also on what is made in it.
    /// </summary>
    static bool OthersCan(int rights, FileSystemSecurity security, SecurityIdentifier administrators, bool inside)
    {
        bool IsTrusted(SecurityIdentifier sid) => sid == administrators || IsAdministrators(sid);
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrusted(owner)) return true;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || ((int)rule.FileSystemRights & rights) == 0) continue;
            if (!inside && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            var who = (SecurityIdentifier)rule.IdentityReference;
            // "Creator owner" is whoever makes a file here, which only those allowed to can.
            if (!IsTrusted(who) && !who.IsWellKnown(WellKnownSidType.CreatorOwnerSid)) return true;
        }
        return false;
    }

    const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    static bool IsAdministrators(SecurityIdentifier sid) => sid.Value == TrustedInstaller || sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.IsWellKnown(WellKnownSidType.AccountAdministratorSid)
        || sid.IsWellKnown(WellKnownSidType.AccountDomainAdminsSid) || sid.IsWellKnown(WellKnownSidType.AccountEnterpriseAdminsSid);

    /// <summary>
    /// Whether nothing but this program (its setup, and what an update leaves for a moment) is in the folder. A DLL counts as
    /// somebody else's: a program loads those from its own folder.
    /// </summary>
    static bool HoldsOnlyOurs(DirectoryInfo dir) => dir.EnumerateFileSystemInfos().All(e => e is FileInfo && IsOurs(e.Name));

    internal static bool IsOurs(string fileName) => OurFiles().IsMatch(fileName);

    [GeneratedRegex(@"^(RockPreview[^\\]*\.exe(\.new|\.old[0-9]*)?|desktop\.ini|Thumbs\.db)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OurFiles();

    /// <summary>In Program Files, where a folder that is made can be changed only by administrators.</summary>
    internal static bool IsInProgramFiles(string folder)
    {
        string full = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }.Select(Environment.GetFolderPath)
            .Any(root => root.Length > 0 && full.Length > root.Length + 1 && full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether the folder's drive has permissions at all: FAT and exFAT (USB sticks, memory cards) don't.</summary>
    static bool KeepsPermissions(string folder)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(folder)) is not { Length: > 0 } root || root.StartsWith(@"\\", StringComparison.Ordinal)
                || !new DriveInfo(root).DriveFormat.Contains("FAT", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return true; } // found out when the folder is made
    }
}
