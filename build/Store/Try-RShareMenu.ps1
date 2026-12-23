# Uses the library behind RShare in File Explorer's menu (src\RShareMenu, compiled to machine code) once, as Windows does:
# makes the class the package's manifest names and asks for its name, its picture and whether it shows. Writes "ok" or what
# is wrong. Build\Package-Store.ps1 runs it in a process of its own: the library can't be unloaded again.
param([Parameter(Mandatory)][string]$Library, [Parameter(Mandatory)][string]$Class)
$ErrorActionPreference = "Stop"
Add-Type @'
using System;
using System.IO;
using System.Runtime.InteropServices;

public static class RShareMenuTrial
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string file);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    delegate int GetClassObject(ref Guid type, ref Guid iid, out IntPtr result);
    delegate int CanUnloadNow();

    [ComImport, Guid("00000001-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClassFactory { [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr result); }

    [ComImport, Guid("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IExplorerCommand
    {
        [PreserveSig] int GetTitle(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetIcon(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] out string icon);
        [PreserveSig] int GetToolTip(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] out string tip);
        [PreserveSig] int GetCanonicalName(out Guid name);
        [PreserveSig] int GetState(IntPtr items, int okToBeSlow, out uint state);
    }

    static T Function<T>(IntPtr module, string name) { return (T)(object)Marshal.GetDelegateForFunctionPointer(GetProcAddress(module, name), typeof(T)); }

    public static string Run(string file, string type)
    {
        IntPtr module = LoadLibraryW(file);
        if (module == IntPtr.Zero) return "it doesn't load (error " + Marshal.GetLastWin32Error() + ")";
        Guid id = new Guid(type), iid = typeof(IClassFactory).GUID;
        IntPtr p;
        int hr = Function<GetClassObject>(module, "DllGetClassObject")(ref id, ref iid, out p);
        if (hr != 0) return "it doesn't know the class " + type + " (0x" + hr.ToString("X8") + ")";
        var factory = (IClassFactory)Marshal.GetUniqueObjectForIUnknown(p);
        Marshal.Release(p);
        iid = typeof(IExplorerCommand).GUID;
        hr = factory.CreateInstance(IntPtr.Zero, ref iid, out p);
        if (hr != 0) return "it doesn't make its command (0x" + hr.ToString("X8") + ")";
        var command = (IExplorerCommand)Marshal.GetUniqueObjectForIUnknown(p);
        Marshal.Release(p);
        string title, icon;
        uint state;
        hr = command.GetTitle(IntPtr.Zero, out title);
        if (hr != 0 || title != "RShare") return "its name is \"" + title + "\" (0x" + hr.ToString("X8") + ")";
        hr = command.GetIcon(IntPtr.Zero, out icon);
        if (hr != 0 || !File.Exists(icon)) return "its picture isn't there: " + icon + " (0x" + hr.ToString("X8") + ")";
        hr = command.GetState(IntPtr.Zero, 0, out state);
        if (hr != 0 || state != 2) return "with nothing selected its state is " + state + " (0x" + hr.ToString("X8") + "), not hidden";
        Marshal.FinalReleaseComObject(command);
        Marshal.FinalReleaseComObject(factory);
        hr = Function<CanUnloadNow>(module, "DllCanUnloadNow")();
        return hr == 0 ? "ok" : "it stays in use: Windows would never end its process";
    }
}
'@
[RShareMenuTrial]::Run($Library, $Class)
