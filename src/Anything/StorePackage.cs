using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;

namespace Anything;

/// <summary>
/// Rock Preview from the Microsoft Store: the same program, run inside the Store's package (build/Package-Store.ps1). The
/// Store installs, updates and removes it, so Setup, the update check and the service stay out of it, and it changes
/// nothing in Windows that would outlive the package (File Explorer stays as it is). Its package may not ask for
/// administrator rights (Microsoft refused allowElevation on 2026-11-24), so its window never restarts elevated and it
/// indexes by scanning folders, unless its opt-in helper (<see cref="IndexHelper"/>, started elevated through
/// shell:AppsFolder with Windows' permission) or a service Setup installed reads the drives for it. Windows starts it with
/// Windows through the package's startup task (off unless turned on; the first window offers it once), and again after a
/// Store update (<see cref="RegisterRestartAfterUpdate"/>, taken back when the user quits); its own restarts go through
/// its app alias, which starts it inside its package.
/// </summary>
internal static class StorePackage
{
    /// <summary>The package's family name (Partner Center's Package Family Name), or null outside the Store's package.</summary>
    public static string? FamilyName { get; } = ReadFamilyName();

    /// <summary>Running from the Store's package.</summary>
    public static bool IsInstalled => FamilyName is not null;

    /// <summary>The startup task's ID in the package's manifest (build/Store/AppxManifest.xml).</summary>
    public const string StartupTaskId = "RockPreviewStartup";

    /// <summary>
    /// The app alias the package declares (build/Store/AppxManifest.xml): %LOCALAPPDATA%\Microsoft\WindowsApps\RockPreview.exe.
    /// Started through it, Rock Preview runs inside its package; its program file in the package's folder changes with
    /// each version.
    /// </summary>
    public static string AliasPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "WindowsApps", "RockPreview.exe");

    /// <summary>The program that starts Rock Preview again: the app alias in the Store's package, else this program file.</summary>
    public static string LaunchPath => IsInstalled && File.Exists(AliasPath) ? AliasPath : Environment.ProcessPath!;

    /// <summary>Rock Preview's page in the Microsoft Store app, which shows a new version and installs it.</summary>
    public static void OpenStorePage() => AnythingApp.OpenWebPage("ms-windows-store://pdp/?PFN=" + FamilyName);

    /// <summary>Settings › Apps › Installed apps, where a Store app is uninstalled.</summary>
    public static void OpenInstalledApps() => AnythingApp.OpenWebPage("ms-settings:appsfeatures");

    /// <summary>Windows started it with Windows (the startup task), what -startup says outside the package.</summary>
    public static bool StartedWithWindows()
    {
        if (!IsInstalled) return false;
        try { return AppInstance.GetActivatedEventArgs()?.Kind == ActivationKind.StartupTask; }
        catch (Exception) { return false; }
    }

    /// <summary>Whether Windows starts Rock Preview with Windows: the startup task, which Task Manager › Startup apps also turns off.</summary>
    public static bool StartsWithWindows()
    {
        try { return IsOn(Wait(async () => (await StartupTask.GetAsync(StartupTaskId)).State)); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Turns the startup task on or off and returns whether it is on. Turned off in Task Manager, it stays off: Windows lets
    /// only the user turn it on again there.
    /// </summary>
    public static bool SetStartsWithWindows(bool on)
    {
        try
        {
            return Wait(async () =>
            {
                var task = await StartupTask.GetAsync(StartupTaskId);
                if (on) return IsOn(await task.RequestEnableAsync());
                task.Disable();
                return false;
            });
        }
        catch (Exception) { return StartsWithWindows(); }
    }

    static bool IsOn(StartupTaskState state) => state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;

    /// <summary>
    /// A Store update closes Rock Preview to replace its files; registered, Windows starts it again afterwards in the tray
    /// (-startup: no window, and the helper's question waits for one). Not after a crash, a hang or a restart of the PC:
    /// the startup task does that when it's on, and two starts would show a window (a forwarded -startup isn't the first).
    /// </summary>
    public static void RegisterRestartAfterUpdate()
    {
        try { RegisterApplicationRestart("-startup", RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT); }
        catch (Exception) { }
    }

    /// <summary>
    /// Takes that registration back when the user quits (the tray's Exit, -exit, a restart of its own, the last window
    /// closed, Task Manager): the process can stay a while after that, finishing a delete or a drop it handed to the
    /// shell, and a Store update applied meanwhile would otherwise start the app the user had just closed. A copy started
    /// during that wait registers itself, so only that one comes back.
    /// </summary>
    public static void UnregisterRestartAfterUpdate()
    {
        try { UnregisterApplicationRestart(); }
        catch (Exception) { }
    }

    const uint RESTART_NO_CRASH = 1, RESTART_NO_HANG = 2, RESTART_NO_REBOOT = 8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int RegisterApplicationRestart(string commandLine, uint flags);

    [DllImport("kernel32.dll")]
    static extern int UnregisterApplicationRestart();

    /// <summary>Waits for Windows' answer on a pool thread (it never needs the UI thread, and the setting is applied at once).</summary>
    static T Wait<T>(Func<Task<T>> work) => Task.Run(work).GetAwaiter().GetResult();

    static string? ReadFamilyName()
    {
        try
        {
            int length = 0;
            // APPMODEL_ERROR_NO_PACKAGE (15700) outside a package; with a package, the length it needs.
            if (GetCurrentPackageFamilyName(ref length, null) != ERROR_INSUFFICIENT_BUFFER) return null;
            var name = new StringBuilder(length);
            return GetCurrentPackageFamilyName(ref length, name) == 0 ? name.ToString() : null;
        }
        catch (Exception) { return null; }
    }

    const int ERROR_INSUFFICIENT_BUFFER = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetCurrentPackageFamilyName(ref int packageFamilyNameLength, StringBuilder? packageFamilyName);
}
