using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Phone;

namespace RShareMenu;

/// <summary>
/// Starts Rock Preview with the files chosen in the menu; a copy that already runs gets them from the one started here, as
/// with every other way of starting it. They go to its standard input, not on its command line: that ends at 32,767
/// characters, which a few hundred files fill.
/// </summary>
internal static unsafe partial class Launcher
{
    /// <summary>What lies beside this library in the package (build/Package-Store.ps1).</summary>
    public const string ProgramName = "RockPreview.exe", IconName = "RockPreview.ico";

    public static bool Start(IReadOnlyList<string> paths) => FindProgram() is { } program && Start(program, PhoneCommand.PackList(paths));

    /// <summary>
    /// Rock Preview by its app alias, the one under this package's own name: started so, it runs inside its package. The
    /// file beside this library when the alias is turned off in Windows' settings.
    /// </summary>
    static string? FindProgram()
    {
        if (StorePackageName.Family is { } family)
        {
            string alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                "Microsoft", "WindowsApps", family, ProgramName);
            if (File.Exists(alias)) return alias;
        }
        return Module.Folder is { } folder && Path.Combine(folder, ProgramName) is var file && File.Exists(file) ? file : null;
    }

    static bool Start(string program, byte[] list)
    {
        var security = new SECURITY_ATTRIBUTES { Length = (uint)sizeof(SECURITY_ATTRIBUTES), InheritHandle = 1 };
        // Room for the whole list, so that writing it doesn't wait until Rock Preview is up and reads it.
        if (!CreatePipe(out nint read, out nint write, &security, (uint)list.Length)) return false;
        try
        {
            bool started = SetHandleInformation(write, HANDLE_FLAG_INHERIT, 0) && Start(program, read);
            CloseHandle(read); // now: with it open here, a Rock Preview that ends early would keep the writing waiting for good
            read = 0;
            if (!started) return false;
            fixed (byte* data = list)
            {
                uint done = 0;
                while (done < (uint)list.Length)
                {
                    if (!WriteFile(write, data + done, (uint)list.Length - done, out uint n, null)) return false;
                    done += n;
                }
            }
            return true;
        }
        finally
        {
            if (read != 0) CloseHandle(read);
            CloseHandle(write); // the end of the list
        }
    }

    /// <summary>Starts the program with <paramref name="input"/> as its standard input: the only handle of this process it gets.</summary>
    static bool Start(string program, nint input)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(null, 1, 0, &size);
        void* attributes = NativeMemory.AllocZeroed(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, &size)) return false;
            try
            {
                if (!UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, &input, (nuint)sizeof(nint), null, null)) return false;
                var start = new STARTUPINFOEX { Size = (uint)sizeof(STARTUPINFOEX), Flags = STARTF_USESTDHANDLES, StdInput = input, Attributes = attributes };
                PROCESS_INFORMATION process;
                fixed (char* file = program)
                fixed (char* line = $"\"{program}\" {PhoneCommand.ListSwitch}\0") // CreateProcess writes in it: a string of its own
                    if (!CreateProcess(file, line, null, null, 1, EXTENDED_STARTUPINFO_PRESENT, null, null, &start, &process)) return false;
                AllowSetForegroundWindow(process.ProcessId); // so that its window comes to the front
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
                return true;
            }
            finally { DeleteProcThreadAttributeList(attributes); }
        }
        finally { NativeMemory.Free(attributes); }
    }

    const uint HANDLE_FLAG_INHERIT = 1, STARTF_USESTDHANDLES = 0x100, EXTENDED_STARTUPINFO_PRESENT = 0x80000;
    const nuint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x20002;

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES { public uint Length; public void* SecurityDescriptor; public int InheritHandle; }

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFOEX
    {
        public uint Size;
        public char* Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public byte* Reserved2;
        public nint StdInput, StdOutput, StdError;
        public void* Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out nint read, out nint write, SECURITY_ATTRIBUTES* security, uint size);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(nint file, byte* data, uint length, out uint written, void* overlapped);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(void* list, uint count, uint flags, nuint* size);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(void* list, uint flags, nuint attribute, void* value, nuint size, void* previous, nuint* returned);
    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(void* list);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(char* program, char* line, void* processSecurity, void* threadSecurity, int inherit, uint flags,
        void* environment, char* directory, STARTUPINFOEX* start, PROCESS_INFORMATION* process);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint process);
}
