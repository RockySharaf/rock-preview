using System.Reflection;
using System.Runtime.InteropServices;
using Anything.Explorer;

namespace Anything.Interop;

/// <summary>
/// Opens files, programs and web addresses through the desktop's Explorer while Rock Preview runs as administrator: they
/// get the signed-in user's normal rights then, as from a window of Explorer's own, and not Rock Preview's.
/// </summary>
internal static class DesktopShell
{
    static bool? s_needed;

    /// <summary>Rock Preview runs as administrator. Otherwise everything opens as it always did, and nothing here is used.</summary>
    public static bool Needed => s_needed ??= Program.IsElevated();

    /// <summary>
    /// Explorer by its full path, so that it is Windows' own: a bare name is looked for in other folders too.
    /// </summary>
    public static string ExplorerPath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>Opens a program with its arguments, or a web address. False when Explorer doesn't answer: nothing was opened then.</summary>
    /// <param name="waitMs">How long to stay until it has started: longer for a setup, which ends right after.</param>
    public static bool Open(string file, string arguments = "", string? folder = null, int waitMs = 500) => Run([(file, arguments, folder, null)], waitMs);

    /// <summary>Opens files, each with its own program: as a double-click would, or with <paramref name="verb"/> (edit, print...).</summary>
    public static bool OpenFiles(IEnumerable<string> paths, string? verb = null) => Run([.. paths.Select(p => (p, "", Path.GetDirectoryName(p), verb))], 500);

    /// <summary>Windows' own list of programs to open a file with: what it runs itself for a type it doesn't know.</summary>
    public static bool OpenWith(string path) => Open(Path.Combine(Environment.SystemDirectory, "OpenWith.exe"), "\"" + path + "\"", Path.GetDirectoryName(path));

    /// <summary>
    /// Has the desktop's Explorer open things one after another, as Windows' ShellExecute takes them; it says itself what it
    /// can't open. False when it doesn't answer (closed, or hanging). On a thread of its own, as Explorer can have a question
    /// for the user first (a file from the internet), and this window must stay usable meanwhile.
    /// </summary>
    static bool Run(IReadOnlyList<(string File, string Arguments, string? Folder, string? Verb)> starts, int waitMs)
    {
        // What opens may come to the front, as if this window had opened it.
        if (Native.GetWindowThreadProcessId(GetShellWindow(), out uint explorer) != 0) Native.AllowSetForegroundWindow(explorer);
        var answer = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            object? shell = null;
            try
            {
                shell = FindShell();
                if (!answer.TrySetResult(shell != null) || shell == null) return; // or answered too late: it was given up on
                foreach (var s in starts)
                {
                    try { shell.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, shell, [s.File, s.Arguments, s.Folder ?? "", s.Verb ?? "", 1 /* SW_SHOWNORMAL */]); }
                    catch (Exception) { } // Explorer has said why
                }
            }
            catch (Exception) { answer.TrySetResult(false); }
            finally { if (shell != null) Marshal.ReleaseComObject(shell); }
        })
        { IsBackground = true, Name = "Opening through Explorer" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!answer.Task.Wait(5000)) answer.TrySetResult(false);
        if (!answer.Task.Result) return false;
        thread.Join(waitMs);
        return true;
    }

    /// <summary>The Shell object of the desktop's own folder view, which lives in Explorer: what it is asked to run, Explorer runs. Null without a desktop.</summary>
    static object? FindShell()
    {
        const int SWC_DESKTOP = 8, SWFO_NEEDDISPATCH = 1;
        object? windows = null, desktop = null, browser = null, view = null, background = null;
        IntPtr browserPtr = IntPtr.Zero, backgroundPtr = IntPtr.Zero;
        try
        {
            windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), throwOnError: true)!); // ShellWindows
            object? folder = 0 /* CSIDL_DESKTOP */, root = null;
            if (windows is not IShellWindows w || w.FindWindowSW(ref folder, ref root, SWC_DESKTOP, out _, SWFO_NEEDDISPATCH, out desktop) != ShellNative.S_OK) return null;
            Guid topLevel = new("4C96BE40-915C-11CF-99D3-00AA004AE837") /* SID_STopLevelBrowser */, iid = typeof(IShellBrowser).GUID;
            if (desktop is not Explorer.IServiceProvider services || services.QueryService(ref topLevel, ref iid, out browserPtr) != ShellNative.S_OK) return null;
            browser = Marshal.GetObjectForIUnknown(browserPtr);
            if (((IShellBrowser)browser).QueryActiveShellView(out view) != ShellNative.S_OK || view is not IShellView shellView) return null;
            Guid dispatch = new("00020400-0000-0000-C000-000000000046");
            if (shellView.GetItemObject(0 /* SVGIO_BACKGROUND */, ref dispatch, out backgroundPtr) != ShellNative.S_OK) return null;
            background = Marshal.GetObjectForIUnknown(backgroundPtr);
            return background.GetType().InvokeMember("Application", BindingFlags.GetProperty, null, background, null);
        }
        finally
        {
            if (backgroundPtr != IntPtr.Zero) Marshal.Release(backgroundPtr);
            if (browserPtr != IntPtr.Zero) Marshal.Release(browserPtr);
            foreach (var o in new[] { background, view, browser, desktop, windows }) if (o != null) Marshal.ReleaseComObject(o);
        }
    }

    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();

    /// <summary>IShellWindows (ExDisp.h), up to the method used here.</summary>
    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IShellWindows
    {
        void Count();
        void Item();
        void NewEnum();
        void Register();
        void RegisterPending();
        void Revoke();
        void OnNavigate();
        void OnActivated();
        [PreserveSig] int FindWindowSW([MarshalAs(UnmanagedType.Struct)] ref object? location, [MarshalAs(UnmanagedType.Struct)] ref object? root, int windowClass,
            out int hwnd, int options, [MarshalAs(UnmanagedType.IDispatch)] out object? window);
    }

    /// <summary>IShellBrowser (ShObjIdl_core.h), up to the method used here.</summary>
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowser
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object? view);
    }
}
