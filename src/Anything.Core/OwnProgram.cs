using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace Anything.Core;

/// <summary>
/// The file this process runs from, kept as it is while the program copies itself with administrator rights (into Program
/// Files, and as the service, which runs as SYSTEM): what is copied is the program that runs, the one Windows gave those
/// rights to, whatever else happens in its folder meanwhile.
/// </summary>
public static partial class OwnProgram
{
    /// <summary>
    /// Opens the program's file so that nobody can replace, rename or change it (or rename its folder) until the result is
    /// disposed, and makes sure it is still the one that runs. Throws <see cref="InvalidOperationException"/> with a line for
    /// the user when it isn't.
    /// </summary>
    public static IDisposable Hold()
    {
        string path = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the setup program.");
        var file = Open(path);
        if (IsNetwork(path) || IsRunning(file.SafeFileHandle)) return file;
        file.Dispose();
        throw new InvalidOperationException("The setup file was replaced while it was running, so nothing was installed. Download it again and run it.");
    }

    internal static FileStream Open(string path, int attempts = FileRetry.Attempts, Action? sleep = null)
    {
        FileStream? file = null;
        // Tried again for a while: a virus scan or a sync program can have a new download open for a moment. With the right
        // to run it, which Windows asks for to compare it with the running program.
        FileRetry.Run(() => file = new FileInfo(path).Create(FileMode.Open, FileSystemRights.ReadAndExecute, FileShare.Read, 1, FileOptions.None, null), attempts, sleep);
        return file!;
    }

    /// <summary>Whether this process runs from the file; also true when Windows can't tell.</summary>
    internal static bool IsRunning(SafeFileHandle file)
    {
        IntPtr handle = file.DangerousGetHandle();
        int status = NtQueryInformationProcess(-1 /* this process */, ProcessImageFileMapping, ref handle, IntPtr.Size, 0);
        GC.KeepAlive(file);
        return status != STATUS_UNSUCCESSFUL;
    }

    /// <summary>On a share the same file can be opened as two that Windows doesn't know are one, so it isn't compared there.</summary>
    static bool IsNetwork(string path)
    {
        try { return path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType == System.IO.DriveType.Network; }
        catch (Exception e) when (e is IOException or ArgumentException) { return false; }
    }

    const int ProcessImageFileMapping = 44, STATUS_UNSUCCESSFUL = unchecked((int)0xC0000001);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(IntPtr process, int informationClass, ref IntPtr file, int size, IntPtr returned);
}
