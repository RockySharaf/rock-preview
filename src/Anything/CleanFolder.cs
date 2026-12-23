using System.Runtime.InteropServices;
using Anything.Core;

namespace Anything;

/// <summary>
/// Setup usually runs in the Downloads folder, among whatever else was downloaded. .NET's own library looks for Windows'
/// DLLs beside the program first, so Setup would use another program's that lies there, and some keep it from starting at
/// all. With any of them there, Setup runs from an empty folder of its own instead.
/// </summary>
/// <remarks>
/// Nothing here may ask Windows through .NET's library: that would load such a file. The functions below are looked for in
/// System32 only (Program.cs). Before Main .NET itself would load two of them, for its event tracing, which is why that is
/// off (EventSourceSupport in Anything.csproj).
/// </remarks>
internal static unsafe class CleanFolder
{
    const int MaxPath = 32768;
    const string Moved = "ROCKPREVIEW_SETUP_MOVED", Prefix = "RockPreview-Setup-";

    /// <summary>The exit code of the copy that did the work from another folder; null when this one can go on where it is.</summary>
    public static int? RunElsewhere(string[] args)
    {
        string exe = Text(&GetModuleFileNameW);
        int cut = exe.LastIndexOf('\\') + 1;
        if (cut == 0 || !SetupLaunch.CanMove(args, exe)) return null;
        if (GetEnvironmentVariableW(Moved, null, 0) != 0)
        {
            SetEnvironmentVariableW(Moved, null); // not for the programs this one starts
            return null;
        }
        if (!HasLibraries(exe[..cut]) || NewFolder() is not { } folder) return null;

        string copy = folder + exe[cut..];
        int? result = null;
        if (CopyFileW(exe, copy, true) && SetEnvironmentVariableW(Moved, "1"))
        {
            var start = new StartupInfo { Size = sizeof(StartupInfo) };
            GetStartupInfoW(&start);
            start.Reserved = 0;
            start.Reserved2 = 0;
            start.ReservedSize = 0;
            ProcessInfo started;
            // The command line stays as it is, with the old path in front: the program goes by where it really runs.
            string line = new(GetCommandLineW());
            char[] own = [.. line, '\0'];
            fixed (char* l = own)
                if (CreateProcessW(copy, l, 0, 0, false, 0, 0, null, &start, &started))
                {
                    AllowSetForegroundWindow(started.ProcessId);
                    WaitForSingleObject(started.Process, uint.MaxValue);
                    result = GetExitCodeProcess(started.Process, out int code) ? code : 1;
                    CloseHandle(started.Thread);
                    CloseHandle(started.Process);
                }
        }
        SetEnvironmentVariableW(Moved, null);
        for (int i = 0; i < 30 && !DeleteFileW(copy) && GetFileAttributesW(copy) != uint.MaxValue; i++) Sleep(100); // a virus scanner may still hold it
        RemoveDirectoryW(folder);
        return result;
    }

    static bool HasLibraries(string folder)
    {
        FindData found;
        nint search = FindFirstFileW(folder + "*", &found);
        if (search == -1) return false;
        bool any = false;
        do
        {
            any = SetupLaunch.IsLibrary(NameOf(&found));
        }
        while (!any && FindNextFileW(search, &found));
        FindClose(search);
        return any;
    }

    /// <summary>
    /// A new, empty folder: in the user's own temporary folder, or, for a copy that runs as administrator, in Windows' and
    /// for administrators only, so that no program without their rights can put anything beside it.
    /// </summary>
    static string? NewFolder()
    {
        nint descriptor = 0;
        string parent;
        if (IsElevated())
        {
            parent = Text(&WindowsFolder).TrimEnd('\\') + "\\Temp\\";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", 1, out descriptor, 0)) return null;
        }
        else
        {
            parent = Text(&TempFolder);
            RemoveOld(parent);
        }
        try
        {
            var security = new SecurityAttributes { Size = sizeof(SecurityAttributes), Descriptor = descriptor };
            string start = parent + Prefix + GetCurrentProcessId().ToString() + "-";
            for (uint i = 1; i < 100; i++)
            {
                string folder = start + i.ToString();
                if (CreateDirectoryW(folder, &security)) return folder + "\\";
                if (GetFileAttributesW(folder) == uint.MaxValue) return null; // not because there is one: there can be none
            }
            return null;
        }
        finally { if (descriptor != 0) LocalFree(descriptor); }
    }

    /// <summary>
    /// Deletes what a copy of a day ago or earlier left in the user's own temporary folder, as they logged off meanwhile, or
    /// a virus scanner held it for longer. Never as administrator: a link there could lead anywhere.
    /// </summary>
    static void RemoveOld(string parent)
    {
        const uint Folder = 0x10, Link = 0x400;
        long now;
        GetSystemTimeAsFileTime(&now);
        FindData found;
        nint search = FindFirstFileW(parent + Prefix + "*", &found);
        if (search == -1) return;
        do
        {
            long changed = (long)found.Times[5] << 32 | found.Times[4];
            if ((found.Attributes & (Folder | Link)) != Folder || now - changed < TimeSpan.TicksPerDay) continue;
            string folder = parent + NameOf(&found) + "\\";
            FindData copy;
            nint files = FindFirstFileW(folder + "*.exe", &copy);
            if (files != -1)
            {
                FindClose(files);
                DeleteFileW(folder + NameOf(&copy));
            }
            RemoveDirectoryW(folder); // only when it is empty
        }
        while (FindNextFileW(search, &found));
        FindClose(search);
    }

    static string NameOf(FindData* found)
    {
        var name = new ReadOnlySpan<char>(found->Name, 260);
        return name[..Math.Max(0, name.IndexOf('\0'))].ToString();
    }

    static bool IsElevated()
    {
        if (!OpenProcessToken(-1, 8 /* TOKEN_QUERY */, out nint token)) return false;
        int elevated = 0;
        bool known = GetTokenInformation(token, 20 /* TokenElevation */, &elevated, sizeof(int), out _);
        CloseHandle(token);
        return known && elevated != 0;
    }

    static string Text(delegate*<nint, char*, int, int> get)
    {
        char* text = stackalloc char[MaxPath];
        int n = get(0, text, MaxPath);
        return n > 0 && n < MaxPath ? new string(text, 0, n) : "";
    }

    static int WindowsFolder(nint _, char* text, int size) => (int)GetSystemWindowsDirectoryW(text, (uint)size);
    static int TempFolder(nint _, char* text, int size) => (int)GetTempPathW((uint)size, text);

    [StructLayout(LayoutKind.Sequential)]
    struct FindData
    {
        public uint Attributes;
        public fixed uint Times[6];
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        public fixed char Name[260];
        public fixed char ShortName[14];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public nint Process, Thread; public uint ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes { public int Size; public nint Descriptor; public int Inherit; }

    [DllImport("kernel32.dll")] static extern int GetModuleFileNameW(nint module, char* text, int size);
    [DllImport("kernel32.dll")] static extern char* GetCommandLineW();
    [DllImport("kernel32.dll")] static extern void GetStartupInfoW(StartupInfo* info);
    [DllImport("kernel32.dll")] static extern uint GetTempPathW(uint size, char* text);
    [DllImport("kernel32.dll")] static extern uint GetSystemWindowsDirectoryW(char* text, uint size);
    [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll")] static extern void GetSystemTimeAsFileTime(long* time);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetEnvironmentVariableW(string name, char* value, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool SetEnvironmentVariableW(string name, string? value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint FindFirstFileW(string pattern, FindData* found);
    [DllImport("kernel32.dll")] static extern bool FindNextFileW(nint search, FindData* found);
    [DllImport("kernel32.dll")] static extern bool FindClose(nint search);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool CreateDirectoryW(string folder, SecurityAttributes* security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool RemoveDirectoryW(string folder);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetFileAttributesW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool CopyFileW(string from, string to, bool failIfExists);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool DeleteFileW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string program, char* line, nint process, nint thread, bool inherit, uint flags, nint environment, string? folder, StartupInfo* start, ProcessInfo* started);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process, out int code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern void Sleep(uint ms);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint memory);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(nint token, int what, int* value, int size, out int needed);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, nint size);
}
