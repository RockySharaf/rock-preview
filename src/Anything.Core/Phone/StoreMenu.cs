namespace Anything.Core.Phone;

/// <summary>
/// RShare in File Explorer's right-click menu for the Microsoft Store's copy, whose package puts it there (the library
/// src/RShareMenu). It shows unless a file of this name lies in the package's own folder. A file, since the library asks at
/// every right-click, in a process of its own, and has no settings to read; Windows deletes it with the package.
/// </summary>
public static class StoreMenu
{
    public const string OffFileName = "RShareMenu.off";

    /// <summary>Whether it shows in the menu, for the package of that family name; always outside a package.</summary>
    public static bool IsOn(string? family) => family is null || !File.Exists(OffFile(family));

    /// <summary>Shows it in the menu or takes it out, from the next right-click on. Throws when the file can't be made or deleted.</summary>
    public static void Set(string family, bool on)
    {
        string file = OffFile(family);
        if (on)
        {
            if (File.Exists(file)) File.Delete(file);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, []);
    }

    static string OffFile(string family) => Path.Combine(Packages, family, "LocalState", OffFileName);

    /// <summary>Where Windows keeps each package's own folder.</summary>
    internal static string Packages { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Packages");
}
