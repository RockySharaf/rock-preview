using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Anything.Interop;

// Every Windows library called here is Windows' own, so it is looked for in System32 only, never beside the program: this
// code also runs as administrator (Rock Preview started so, its setup, its service).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Anything;

static class Program
{
    public const string MutexName = @"Local\Rock Preview.Search.SingleInstance";
    public const string MessageWindowTitle = "Rock Preview.Search.MessageWindow";
    public const int CopyDataMagic = 0x414E5954; // "ANYT"

    [STAThread]
    static int Main(string[] args)
    {
        // Setup with DLLs lying beside it does its work from an empty folder. Before all else: .NET would load them.
        if (!StorePackage.IsInstalled && CleanFolder.RunElsewhere(args) is int done) return done;

        // Looking at an empty card reader or DVD drive (on any thread, in the app, setup or the service) just fails
        // instead of Windows asking "There is no disk in the drive".
        SetErrorMode(GetErrorMode() | SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX);

        // The Rock Preview service and its one-time install (IndexService): no windows. None of it inside the Store's
        // package: a package can't install a service, and one Setup installed runs from its own folder.
        bool runService = args.Length > 0 && args[0].TrimStart('-', '/').Equals("service", StringComparison.OrdinalIgnoreCase);
        bool installService = args.Any(a => a.TrimStart('-', '/').Equals("installservice", StringComparison.OrdinalIgnoreCase));
        bool uninstallService = args.Any(a => a.TrimStart('-', '/').Equals("uninstallservice", StringComparison.OrdinalIgnoreCase));
        if ((runService || installService || uninstallService) && StorePackage.IsInstalled) return ERROR_NOT_SUPPORTED;
        if (runService) return IndexService.RunAsService();
        if (installService) return InstallServiceCommand(args);
        if (uninstallService) return UninstallServiceCommand(quiet: args.Any(a => a.TrimStart('-', '/').Equals("quiet", StringComparison.OrdinalIgnoreCase)));

        // The Store copy's index helper (IndexHelper): started elevated by a running Rock Preview, it reads NTFS drives for
        // it as the service does, then ends with it. No window, mutex or file: it never gets to the startup below.
        if (IndexHelper.IsHelperLaunch(args)) return IndexHelper.Run(args);

        // The single-file build is also the installer: "RockPreview-Setup.exe", -install, -uninstall. The Store installs
        // its own package, and its windows and notifications carry the package's identity.
        if (StorePackage.IsInstalled)
        {
            if (StorePackage.StartedWithWindows()) args = [.. args, "-startup"];
        }
        else
        {
            if (Setup.IsSetupLaunch(args)) return Setup.Run(args);
            Shortcuts.UseAppIdForThisProcess(); // one taskbar button for all windows, matching Rock Preview's shortcuts
        }

        // From File Explorer's short menu (src/RShareMenu), the files for RShare come over the standard input.
        args = Anything.Core.Phone.PhoneCommand.WithList(args, Console.OpenStandardInput);
        var cmd = CommandLine.Parse(args);
        string suffix = cmd.Demo ? ".Demo" : "";

        // Not the Store's copy: its package may not ask for administrator rights (Microsoft refused allowElevation), so -admin
        // does nothing there and it scans folders.
        if (cmd.Admin && !IsElevated() && !StorePackage.IsInstalled)
        {
            // Relaunch elevated; the new process waits for this instance (and any running one) to go away.
            var relaunch = cmd.ToArgs();
            relaunch.Add("-restarted");
            if (RelaunchElevated(relaunch))
            {
                IntPtr existing = FindInstance(suffix, 0);
                if (existing != IntPtr.Zero) Forward(existing, cmd.Demo ? ["--demo", "-exit"] : ["-exit"]);
                return 0;
            }
            // UAC cancelled: continue unelevated.
        }

        // A restarted copy waits for the previous one to save and stop its indexer (can take a while mid-scan).
        using var instance = Anything.Core.InstanceLock.Take(MutexName + suffix, TimeSpan.FromSeconds(cmd.Restarted ? 60 : 0));
        // A copy that had to start without the lock (below) may still run now that it's free: its window tells.
        bool owned = instance.Owned && (cmd.Restarted || FindInstance(suffix, 0) == IntPtr.Zero);
        if (!owned)
        {
            // An elevated Store copy with nothing to do while Rock Preview runs: the index helper's start, should Windows
            // ever drop its arguments on the way. It ends quietly: no second, elevated window, and nothing sent to the one
            // that runs (which would come to the front).
            if (StorePackage.IsInstalled && args.Length == 0 && IsElevated()) return 0;
            IntPtr hwnd = FindInstance(suffix, 3000);
            if (hwnd != IntPtr.Zero) Forward(hwnd, cmd.ToArgs());
            // With no window to hand it to, a lock that is another account's (a copy run as administrator with someone
            // else's password) doesn't keep this account's copy from starting.
            if (hwnd != IntPtr.Zero || !instance.NotOurs) return 0;
        }
        try
        {
            if (cmd.Exit) return 0;

            // Back in the tray after a Store update closes it (only this running copy registers, once it's the one; ExitApp
            // takes it back when the user quits).
            if (StorePackage.IsInstalled && !cmd.Demo) StorePackage.RegisterRestartAfterUpdate();

            ApplicationConfiguration.Initialize();
            Application.OleRequired(); // drag and drop: Windows' folder view and navigation pane register their drop targets as they start
            ShellProcessReference.Register(); // a copy started in the folder view runs on in this process: exit waits for it (and for a delete or drop Rock Preview started)
            AppSettings.MigrateFromAnything(cmd.Demo); // the app used to be called "Anything"
            // Theme must be chosen before any window exists; the full settings load happens in AnythingApp.Create.
            Application.SetColorMode(AppSettings.ColorModeFor(AppSettings.Load(AppSettings.DefaultPath(cmd.Demo)).Theme));
            // "Follow Windows" is what Windows shows now, for the whole run: left to follow it, half the app would turn dark later.
            Application.SetColorMode(Application.IsDarkModeEnabled ? SystemColorMode.Dark : SystemColorMode.Classic);
            SetShellColorMode();
            ToolStripManager.Renderer = new ExplorerRenderer(); // command bar, status bar and every menu look like File Explorer's
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => ReportError(e.Exception, fatal: false);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) ReportError(ex, fatal: true); };
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            Anything.Core.FileRetry.DeleteAside(Environment.ProcessPath!); // the program an update renamed out of the way
            using (var app = AnythingApp.Create(cmd))
            {
                if (app is null) return 1;
                Application.Run(app);
            }
        }
        finally
        {
            instance.Dispose(); // now, not when the process ends: a restarted copy waits for it
        }
        EndWithoutUnloading();
        return 0;
    }

    /// <summary>
    /// Ends the process once everything is saved and closed (ExitApp), without Windows unloading each DLL first. Windows'
    /// PDF renderer (Windows.Data.Pdf, which the preview pane uses) keeps a Direct3D device that it destroys only while
    /// it is being unloaded, and by then Windows has ended the process's other threads: AMD's graphics driver
    /// (atidxx64.dll) then reads freed memory and the app crashes as it closes, and Windows' crash report holds the
    /// program file for a minute (an update in that minute couldn't replace it). The app has nothing left to do at that
    /// point: pinned folders still being put in order are waited for, and so is the shell's work in the process (a copy,
    /// move or delete started in the folder view, or a delete or drop Rock Preview started, which would otherwise stop
    /// mid-file). Another program that was still loading a file for a preview has a few seconds to put it away, or it
    /// would stay behind, hidden.
    /// </summary>
    static void EndWithoutUnloading()
    {
        // The app has closed: an error from a late callback run while this waits is logged, never shown (a box out of
        // nowhere after the app has gone would look like a crash, and its window would keep the wait going).
        Volatile.Write(ref s_exiting, 1);
        Explorer.QuickAccessPins.WaitForMoves(TimeSpan.FromSeconds(30));
        Anything.Preview.Interop.OutsideHandler.WaitForAll(10_000);
        ShellProcessReference.WaitForShellWork();
        TerminateProcess(GetCurrentProcess(), 0);
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process, uint exitCode);

    static int s_reporting, s_exiting;

    /// <summary>Logs to %LOCALAPPDATA%\Rock Preview\error.log and tells the user; UI-thread errors are survivable.</summary>
    static void ReportError(Exception ex, bool fatal)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rock Preview");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"), $"[{DateTime.Now:O}] {(fatal ? "FATAL " : "")}{ex}\r\n\r\n");
        }
        catch { }
        if (Volatile.Read(ref s_exiting) != 0) return;
        if (Interlocked.Exchange(ref s_reporting, 1) != 0) return;
        try
        {
            MessageBox.Show($"An unexpected error occurred{(fatal ? " and Rock Preview must close" : "")}.\n\n{ex.Message}\n\nDetails were written to %LOCALAPPDATA%\\Rock Preview\\error.log.",
                "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { Volatile.Write(ref s_reporting, 0); }
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>Starts this executable again with the current rights (an elevated instance stays elevated, no UAC prompt).</summary>
    public static bool Relaunch(IEnumerable<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(StorePackage.LaunchPath, CommandLine.Quote(args))
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.CurrentDirectory,
            };
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>
    /// "-installservice -for SID": installs the Rock Preview service for that user (run elevated, from the app or Setup,
    /// after Windows asked the user once). Returns 0 on success.
    /// </summary>
    static int InstallServiceCommand(string[] args)
    {
        if (!IsElevated()) return 5; // ERROR_ACCESS_DENIED
        int i = Array.FindIndex(args, a => a.TrimStart('-', '/').Equals("for", StringComparison.OrdinalIgnoreCase));
        try
        {
            var user = i >= 0 && i + 1 < args.Length ? new System.Security.Principal.SecurityIdentifier(args[i + 1]) : WindowsIdentity.GetCurrent().User!;
            IndexService.Install(user);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Rock Preview couldn't install its service.\n\n{ex.Message}", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// <summary>-uninstallservice [-quiet]: with -quiet (the uninstall, which says it itself) no message on failure.</summary>
    static int UninstallServiceCommand(bool quiet)
    {
        if (!IsElevated()) return 5;
        try { IndexService.Uninstall(); return 0; }
        catch (Exception ex)
        {
            if (quiet) Setup.Log(ex); // the uninstall says it couldn't, and the reason is in the setup log
            else MessageBox.Show($"Rock Preview couldn't remove its service.\n\n{ex.Message}", "Rock Preview", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    const int ERROR_NOT_SUPPORTED = 50;

    /// <summary>
    /// Runs this executable elevated and waits for it: its exit code, or -1 when the UAC prompt was declined. Never in the
    /// Store's package, which may not ask for elevation: -1 there, as if declined (nothing changes).
    /// </summary>
    public static int RunElevatedAndWait(IEnumerable<string> args)
    {
        if (StorePackage.IsInstalled) return -1;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, CommandLine.Quote(args))
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            });
            if (p == null) return -1;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception) { return -1; }
    }

    /// <summary>
    /// Starts this executable elevated. Returns false when the UAC prompt was cancelled or failed, and always in the Store's
    /// package, which may not ask for elevation (nothing is started there).
    /// </summary>
    public static bool RelaunchElevated(IEnumerable<string> args)
    {
        if (StorePackage.IsInstalled) return false;
        try
        {
            var psi = new ProcessStartInfo(StorePackage.LaunchPath, CommandLine.Quote(args))
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.CurrentDirectory,
            };
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    static IntPtr FindInstance(string suffix, int waitMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            IntPtr h = Native.FindWindowEx(Native.HWND_MESSAGE, IntPtr.Zero, null, MessageWindowTitle + suffix);
            if (h != IntPtr.Zero || sw.ElapsedMilliseconds >= waitMs) return h;
            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// Sends a command line to the running Rock Preview (or with <paramref name="demo"/>, the running demo), if there is
    /// one (setup uses it to close the app).
    /// </summary>
    public static bool ForwardToRunning(IReadOnlyList<string> args, bool demo = false)
    {
        IntPtr hwnd = FindInstance(demo ? ".Demo" : "", 0);
        if (hwnd == IntPtr.Zero) return false;
        Forward(hwnd, args);
        return true;
    }

    /// <summary>The process ID of the running copy (whatever its folder or file name), or null when none runs.</summary>
    public static int? RunningInstanceId(bool demo = false)
    {
        IntPtr hwnd = FindInstance(demo ? ".Demo" : "", 0);
        if (hwnd == IntPtr.Zero) return null;
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == 0 ? null : (int)pid;
    }

    /// <summary>Sends the command line to the running instance's message window via WM_COPYDATA.</summary>
    static void Forward(IntPtr hwnd, IReadOnlyList<string> args)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        Native.AllowSetForegroundWindow(pid);
        byte[] bytes = Encoding.Unicode.GetBytes(string.Join('\0', args));
        IntPtr mem = Marshal.AllocHGlobal(bytes.Length + 2);
        try
        {
            Marshal.Copy(bytes, 0, mem, bytes.Length);
            Marshal.WriteInt16(mem, bytes.Length, 0);
            var cds = new Native.COPYDATASTRUCT { dwData = CopyDataMagic, cbData = bytes.Length, lpData = mem };
            // Not forever: a copy whose window has stopped responding mustn't hang this one (an uninstall then goes on to
            // its own wait and, if it must, ends that copy).
            SendMessageTimeout(hwnd, Native.WM_COPYDATA, IntPtr.Zero, ref cds, SMTO_ABORTIFHUNG, 10_000, out _);
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    const uint SMTO_ABORTIFHUNG = 0x0002;
    [DllImport("user32.dll")]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, ref Native.COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);

    const uint SEM_FAILCRITICALERRORS = 0x0001, SEM_NOOPENFILEERRORBOX = 0x8000;

    [DllImport("kernel32.dll")]
    static extern uint SetErrorMode(uint mode);
    [DllImport("kernel32.dll")]
    static extern uint GetErrorMode();

    /// <summary>
    /// Windows' own parts of the app (the folder view, its context menus and scroll bars) follow the theme the app draws
    /// in, as File Explorer's do. Without it the folder view stayed white with the app and Windows both dark. That is the
    /// theme WinForms chose, not the setting: "Follow Windows" draws light on Windows 10, where WinForms has no dark mode.
    /// A theme change restarts the app, so once at start is enough. Uxtheme's undocumented ordinal 135 is
    /// SetPreferredAppMode from Windows 10 1903 (build 18362) and AllowDarkModeForApp(bool) on 1809 (build 17763), so it
    /// is called by the signature that build has; earlier builds don't have it, and nothing changes there.
    /// </summary>
    static void SetShellColorMode()
    {
        int build = Environment.OSVersion.Version.Build;
        try
        {
            if (build >= 18362) SetPreferredAppMode(Application.IsDarkModeEnabled ? 2 /* ForceDark */ : 3 /* ForceLight */);
            else if (build >= 17763) AllowDarkModeForApp(Application.IsDarkModeEnabled);
        }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    static extern bool AllowDarkModeForApp([MarshalAs(UnmanagedType.Bool)] bool allow);
}
