using Anything.Core.Phone;

namespace Anything;

/// <summary>
/// RShare in File Explorer's own menu: right-click › Send to › RShare (on Windows 11 under Show more options). It is a
/// shortcut in this account's Send to folder, which Windows starts once with everything that is selected; a command of our
/// own in that menu would be started once per file. Not for the Store's copy: Windows keeps what a package writes there to
/// the package itself.
/// </summary>
internal static class SendToMenu
{
    static string Shortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.SendTo, Environment.SpecialFolderOption.DoNotVerify), Setup.SendToName + ".lnk");

    /// <summary>
    /// Whether it is in the menu, for <paramref name="exe"/> or another copy that is there (whichever it starts, the copy
    /// that runs gets the files).
    /// </summary>
    public static bool IsOn(string exe) => OurTarget() is { } target && (Setup.SamePath(target, exe) || File.Exists(target));

    /// <summary>Whether it is in the menu and starts <paramref name="exe"/>: what that copy leaves behind when its file is deleted.</summary>
    public static bool Starts(string exe) => OurTarget() is { } target && Setup.SamePath(target, exe);

    /// <summary>Puts it in the menu, starting <paramref name="exe"/>, or takes it out. Throws when Windows refuses.</summary>
    public static void Set(bool on, string exe)
    {
        if (on) Shortcuts.Create(Shortcut, exe, PhoneCommand.Switch, "Get these files on your phone by scanning a code");
        else if (OurTarget() is not null) File.Delete(Shortcut);
    }

    /// <summary>
    /// The installed copy starts: the first time ever (not <paramref name="made"/>) it is put in the menu. Later only one
    /// whose program is gone is given to this copy: taken out by the user, it stays out.
    /// </summary>
    public static void KeepUp(string exe, bool made)
    {
        if (made ? OurTarget() is { } target && !File.Exists(target) : !File.Exists(Shortcut)) Set(true, exe);
    }

    /// <summary>The program the shortcut starts, when it is there and ours, not something else of that name.</summary>
    static string? OurTarget() =>
        File.Exists(Shortcut) && Shortcuts.Read(Shortcut) is { } link && link.Arguments.StartsWith(PhoneCommand.Switch, StringComparison.OrdinalIgnoreCase) ? link.Path : null;
}
