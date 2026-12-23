using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Anything.Core.Phone;
using RShareMenu;

namespace Anything.Tests.Phone;

/// <summary>
/// RShare in File Explorer's right-click menu, for the Microsoft Store's copy (src/RShareMenu): used here as Windows uses
/// it, through the functions its library exports and COM, with real items of Windows' shell. In the package it is the same
/// code compiled to machine code; build/Package-Store.ps1 loads that one once.
/// </summary>
[Collection(nameof(RShareMenuTests))] // its switch and its folder are the library's own, one each
public sealed unsafe class RShareMenuTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("rshare-menu-").FullName;
    readonly string _packages = StoreMenu.Packages;

    public RShareMenuTests() => StoreMenu.Packages = Path.Combine(_dir, "Packages");

    public void Dispose()
    {
        StoreMenu.Packages = _packages;
        Module.Folder = null;
        // The stand-in program may still be ending.
        for (int i = 0; ; i++)
        {
            try { Directory.Delete(_dir, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 100) { Thread.Sleep(50); }
        }
    }

    // ---- the library, as Windows calls it ----

    [Fact]
    public void Windows_gets_the_command_through_the_library_s_class_and_the_count_goes_back_to_none()
    {
        Assert.Equal(0, CanUnload());
        nint factory = ClassObject(new Guid(MenuCommand.ClassId), typeof(IClassFactory).GUID, out int hr);
        Assert.Equal(0, hr);
        Assert.Equal(1, CanUnload()); // S_FALSE: in use
        var command = Create(factory);
        Marshal.Release(factory);
        Assert.Equal(1, CanUnload());
        Assert.Equal(0, command.GetTitle(null, out string? title));
        Assert.Equal("RShare", title);
        Assert.Equal(0, command.GetCanonicalName(out var name));
        Assert.Equal(new Guid(MenuCommand.ClassId), name);
        Assert.Equal(0, command.GetFlags(out uint flags));
        Assert.Equal(0u, flags);
        Assert.Equal(NotImplemented, command.GetToolTip(null, out string? tip));
        Assert.Null(tip);
        Assert.Equal(NotImplemented, command.EnumSubCommands(out nint more));
        Assert.Equal(0, more);
        Marshal.FinalReleaseComObject(command);
        Assert.Equal(0, CanUnload()); // nothing left: Windows ends the process it runs in
    }

    [Fact]
    public void Another_class_or_interface_is_refused()
    {
        Assert.Equal(0, ClassObject(Guid.NewGuid(), typeof(IClassFactory).GUID, out int hr));
        Assert.Equal(unchecked((int)0x80040111), hr); // CLASS_E_CLASSNOTAVAILABLE
        Assert.Equal(0, ClassObject(new Guid(MenuCommand.ClassId), typeof(IShellItemArray).GUID, out hr));
        Assert.Equal(unchecked((int)0x80004002), hr); // E_NOINTERFACE
        Assert.Equal(0, CanUnload());
    }

    [Fact]
    public void Its_icon_lies_beside_it_in_the_package()
    {
        Module.Folder = @"C:\Program Files\WindowsApps\some package";
        var command = Create();
        Assert.Equal(0, command.GetIcon(null, out string? icon));
        Assert.Equal(@"C:\Program Files\WindowsApps\some package\RockPreview.ico", icon);
        Marshal.FinalReleaseComObject(command);
    }

    // ---- when it shows ----

    [Fact]
    public void It_shows_for_files_and_folders_and_not_for_a_drive_or_what_has_no_path()
    {
        string file = NewFile("a.txt");
        var command = Create();
        Assert.Equal(Shown, State(command, Items(file)));
        Assert.Equal(Shown, State(command, Items(_dir)));
        Assert.Equal(Shown, State(command, Items(file, _dir)));
        Assert.Equal(Hidden, State(command, Items(Path.GetPathRoot(_dir)!)));
        Assert.Equal(Hidden, State(command, Items("shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"))); // This PC
        Assert.Equal(Hidden, State(command, null));
        Marshal.FinalReleaseComObject(command);
    }

    [Fact]
    public void The_switch_is_a_file_in_the_package_s_own_folder()
    {
        const string family = "Some.App_1234567890abc";
        Assert.True(StoreMenu.IsOn(family));
        StoreMenu.Set(family, true); // already so
        Assert.True(StoreMenu.IsOn(family));
        StoreMenu.Set(family, false);
        Assert.False(StoreMenu.IsOn(family));
        Assert.True(File.Exists(Path.Combine(_dir, "Packages", family, "LocalState", "RShareMenu.off")));
        StoreMenu.Set(family, false);
        Assert.False(StoreMenu.IsOn(family));
        Assert.True(StoreMenu.IsOn("Another.App_1234567890abc"));
        StoreMenu.Set(family, true);
        Assert.True(StoreMenu.IsOn(family));
        Assert.True(StoreMenu.IsOn(null)); // outside a package there is no switch
    }

    // ---- what it hands over ----

    [Fact]
    public void The_paths_come_in_order_and_no_more_than_asked_for()
    {
        string[] files = [.. Enumerable.Range(0, 12).Select(i => NewFile($"number {i:00} - ä☃.txt"))];
        var items = Items(files);
        nint p = Marshal.GetComInterfaceForObject<object, IShellItemArray>(items!);
        try
        {
            Assert.Equal(files, ItemList.Paths((void*)p, 100));
            Assert.Equal(files[..5], ItemList.Paths((void*)p, 5));
            Assert.Empty(ItemList.Paths(null, 5));
        }
        finally { Marshal.Release(p); }
    }

    [Fact]
    public void Everything_chosen_arrives_at_the_program_however_long_the_list()
    {
        // The program's place is taken by one that copies its standard input into a file: 501 paths of 250 characters,
        // which no command line holds.
        string[] files = [.. Enumerable.Range(0, PhoneServer.MaxOffers + 1).Select(i => $@"C:\{new string('ä', 200)}\{i:000} {new string('b', 40)}.txt")];
        Module.Folder = Stand();
        Assert.True(Launcher.Start(files));
        Assert.Equal(files, Received());
    }

    [Fact]
    public void Chosen_in_the_menu_the_files_go_to_the_program()
    {
        string[] files = [NewFile("one, two.txt"), NewFile("-three.txt"), Directory.CreateDirectory(Path.Combine(_dir, "a folder")).FullName];
        Module.Folder = Stand();
        var command = Create();
        Assert.Equal(0, command.Invoke(Items(files), 0));
        Assert.Equal(files, Received());
        Module.Folder = Path.Combine(_dir, "nothing here");
        Assert.True(command.Invoke(Items(files), 0) < 0); // no program: an error, no crash
        Marshal.FinalReleaseComObject(command);
    }

    [Fact]
    public void The_list_takes_the_place_of_its_switch()
    {
        string[] files = [@"C:\a b\one.txt", @"\\server\share\two.txt", "C:\\lone \ud800 half.txt"];
        var list = new MemoryStream(PhoneCommand.PackList(files));
        Assert.Equal(["--demo", "-rshare", .. files, "-restarted"], PhoneCommand.WithList(["--demo", "-rsharelist", "-restarted"], () => list));
        // Without the switch the input isn't touched.
        string[] others = ["-rshare", @"C:\a.txt"];
        Assert.Same(others, PhoneCommand.WithList(others, () => throw new InvalidOperationException()));
    }

    [Fact]
    public void A_list_that_can_t_be_read_just_opens_the_window()
    {
        Assert.Equal(["-rshare"], PhoneCommand.WithList(["-rsharelist"], () => throw new IOException()));
        Assert.Equal(["-rshare"], PhoneCommand.WithList(["-rsharelist"], () => Stream.Null));
        // Nothing but whole paths: no switch can come in this way.
        var odd = new MemoryStream(Encoding.Unicode.GetBytes("-exit\0relative.txt\0\0C:\\a.txt\0-admin"));
        Assert.Equal(["-rshare", @"C:\a.txt"], PhoneCommand.WithList(["-rsharelist"], () => odd));
    }

    // ---- the package ----

    [Fact]
    public void The_manifest_puts_this_command_on_files_and_folders()
    {
        var manifest = XDocument.Load(Path.Combine(RepoRoot(), "build", "Store", "AppxManifest.xml"));
        XNamespace com = "http://schemas.microsoft.com/appx/manifest/com/windows10", desktop5 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/5";
        // In a process of its own (SurrogateServer), never inside File Explorer.
        var type = manifest.Descendants(com + "SurrogateServer").Single().Elements(com + "Class").Single();
        Assert.Equal(MenuCommand.ClassId, (string?)type.Attribute("Id"));
        Assert.Equal("RShareMenu.dll", (string?)type.Attribute("Path"));
        Assert.Equal(typeof(MenuCommand).Assembly.GetName().Name + ".dll", (string?)type.Attribute("Path"));
        var types = manifest.Descendants(desktop5 + "ItemType").ToDictionary(e => (string)e.Attribute("Type")!, e => (string?)e.Elements(desktop5 + "Verb").Single().Attribute("Clsid"));
        Assert.Equal(["*", "Directory"], types.Keys.Order(StringComparer.Ordinal));
        Assert.All(types.Values, id => Assert.Equal(MenuCommand.ClassId, id));
        string pack = File.ReadAllText(Path.Combine(RepoRoot(), "build", "Package-Store.ps1"));
        Assert.Contains("RShareMenu.dll", pack);
        Assert.Contains(Launcher.IconName, pack);
    }

    // ---- helpers ----

    const int NotImplemented = unchecked((int)0x80004001);
    const uint Shown = 0, Hidden = 2;

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    string NewFile(string name)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, "x");
        return path;
    }

    /// <summary>A folder with a RockPreview.exe that writes its standard input to "got" and is done.</summary>
    string Stand()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_dir, "program")).FullName;
        File.Copy(StandProgram.Value, Path.Combine(folder, "RockPreview.exe"), true);
        return folder;
    }

    /// <summary>Made once: the C# compiler that is part of Windows (.NET Framework 4) builds it.</summary>
    static readonly Lazy<string> StandProgram = new(() =>
    {
        string folder = Directory.CreateTempSubdirectory("rshare-stand-").FullName, exe = Path.Combine(folder, "stand.exe"), source = Path.Combine(folder, "stand.cs");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(folder, true); } catch (Exception) { } };
        File.WriteAllText(source, """
            using System; using System.IO;
            static class Stand {
                static int Main(string[] args) {
                    if (args.Length != 1 || args[0] != "-rsharelist") return 1;
                    string got = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "got");
                    using (var from = Console.OpenStandardInput()) using (var to = File.Create(got + ".part")) from.CopyTo(to);
                    File.Move(got + ".part", got);
                    return 0;
                }
            }
            """);
        string csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(csc, $"/nologo /target:winexe /out:\"{exe}\" \"{source}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        string said = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(File.Exists(exe), said);
        return exe;
    });

    string[] Received()
    {
        string got = Path.Combine(_dir, "program", "got");
        Assert.True(SpinWait.SpinUntil(() => File.Exists(got), TimeSpan.FromSeconds(30)), "the program got nothing");
        for (int i = 0; ; i++)
        {
            try { return new string(MemoryMarshal.Cast<byte, char>(File.ReadAllBytes(got))).Split('\0'); }
            catch (IOException) when (i < 50) { Thread.Sleep(20); }
        }
    }

    static nint ClassObject(Guid type, Guid iid, out int hr)
    {
        delegate* unmanaged<Guid*, Guid*, void**, int> get = &MenuCommand.GetClassObject;
        void* result;
        hr = get(&type, &iid, &result);
        return (nint)result;
    }

    static int CanUnload()
    {
        delegate* unmanaged<int> can = &MenuCommand.CanUnloadNow;
        return can();
    }

    static IExplorerCommand Create()
    {
        nint factory = ClassObject(new Guid(MenuCommand.ClassId), typeof(IClassFactory).GUID, out int hr);
        Marshal.ThrowExceptionForHR(hr);
        try { return Create(factory); }
        finally { Marshal.Release(factory); }
    }

    static IExplorerCommand Create(nint factory)
    {
        var maker = (IClassFactory)Marshal.GetUniqueObjectForIUnknown(factory);
        try
        {
            var iid = typeof(IExplorerCommand).GUID;
            Marshal.ThrowExceptionForHR(maker.CreateInstance(0, ref iid, out nint command));
            try { return (IExplorerCommand)Marshal.GetUniqueObjectForIUnknown(command); }
            finally { Marshal.Release(command); }
        }
        finally { Marshal.FinalReleaseComObject(maker); }
    }

    static uint State(IExplorerCommand command, IShellItemArray? items)
    {
        Assert.Equal(0, command.GetState(items, 0, out uint state));
        return state;
    }

    static IShellItemArray? Items(params string[] paths)
    {
        var ids = new nint[paths.Length];
        try
        {
            for (int i = 0; i < paths.Length; i++) Marshal.ThrowExceptionForHR(SHParseDisplayName(paths[i], 0, out ids[i], 0, 0));
            Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)ids.Length, ids, out var items));
            return items;
        }
        finally { foreach (nint id in ids) Marshal.FreeCoTaskMem(id); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string name, nint context, out nint id, uint ask, nint got);
    [DllImport("shell32.dll")]
    static extern int SHCreateShellItemArrayFromIDLists(uint count, nint[] ids, out IShellItemArray items);

    [ComImport, Guid("00000001-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClassFactory
    {
        [PreserveSig] int CreateInstance(nint outer, ref Guid iid, out nint result);
        [PreserveSig] int LockServer(bool on);
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemArray { }

    /// <summary>As declared in the Windows SDK's shobjidl_core.h, apart from the library's own table of functions.</summary>
    [ComImport, Guid("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IExplorerCommand
    {
        [PreserveSig] int GetTitle(IShellItemArray? items, [MarshalAs(UnmanagedType.LPWStr)] out string? name);
        [PreserveSig] int GetIcon(IShellItemArray? items, [MarshalAs(UnmanagedType.LPWStr)] out string? icon);
        [PreserveSig] int GetToolTip(IShellItemArray? items, [MarshalAs(UnmanagedType.LPWStr)] out string? tip);
        [PreserveSig] int GetCanonicalName(out Guid name);
        [PreserveSig] int GetState(IShellItemArray? items, int okToBeSlow, out uint state);
        [PreserveSig] int Invoke(IShellItemArray? items, nint bindContext);
        [PreserveSig] int GetFlags(out uint flags);
        [PreserveSig] int EnumSubCommands(out nint commands);
    }
}
