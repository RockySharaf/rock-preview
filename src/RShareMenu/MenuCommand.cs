using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Core.Phone;

// Every Windows library called here is Windows' own: looked for in System32 only, never beside this one.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RShareMenu;

/// <summary>
/// RShare in the menu File Explorer shows for selected files and folders (IExplorerCommand). Windows makes it through
/// DllGetClassObject in a process of its own, asks for its name, icon and state each time a menu opens, and calls Invoke
/// when it is chosen: the paths then go to Rock Preview (<see cref="Launcher"/>), which does the rest.
/// <para>One command and one factory, made once and never freed: they hold nothing, so all callers share them. What is
/// counted is only how many references are out, for DllCanUnloadNow: with none left Windows ends the process. Written by
/// hand rather than through .NET's COM wrappers, whose objects live until a garbage collection that an idle process never
/// has.</para>
/// </summary>
internal static unsafe class MenuCommand
{
    /// <summary>The command's class, as the package's manifest names it (build/Store/AppxManifest.xml).</summary>
    public const string ClassId = "45f5fb52-fa2d-4434-9ce8-4eb2c25bfa8a";

    public const string Title = "RShare";

    const int S_OK = 0, S_FALSE = 1, E_NOTIMPL = unchecked((int)0x80004001), E_NOINTERFACE = unchecked((int)0x80004002),
        E_POINTER = unchecked((int)0x80004003), E_FAIL = unchecked((int)0x80004005),
        CLASS_E_NOAGGREGATION = unchecked((int)0x80040110), CLASS_E_CLASSNOTAVAILABLE = unchecked((int)0x80040111);
    const uint ECS_ENABLED = 0, ECS_HIDDEN = 2, ECF_DEFAULT = 0;

    static readonly Guid s_class = new(ClassId),
        IID_IUnknown = new("00000000-0000-0000-c000-000000000046"),
        IID_IClassFactory = new("00000001-0000-0000-c000-000000000046"),
        IID_IExplorerCommand = new("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9");

    /// <summary>References handed out, and locks held, by whoever uses this library.</summary>
    static int s_out;

    // An object is a pointer to its table of functions, here in memory that is never freed.
    static readonly void** s_factory = Make(
        (delegate* unmanaged<void*, Guid*, void**, int>)&FactoryQueryInterface, &AddRef, &Release,
        [(nint)(delegate* unmanaged<void*, void*, Guid*, void**, int>)&CreateInstance, (nint)(delegate* unmanaged<void*, int, int>)&LockServer]);
    static readonly void** s_command = Make(
        (delegate* unmanaged<void*, Guid*, void**, int>)&CommandQueryInterface, &AddRef, &Release,
        [
            (nint)(delegate* unmanaged<void*, void*, char**, int>)&GetTitle,
            (nint)(delegate* unmanaged<void*, void*, char**, int>)&GetIcon,
            (nint)(delegate* unmanaged<void*, void*, char**, int>)&GetToolTip,
            (nint)(delegate* unmanaged<void*, Guid*, int>)&GetCanonicalName,
            (nint)(delegate* unmanaged<void*, void*, int, uint*, int>)&GetState,
            (nint)(delegate* unmanaged<void*, void*, void*, int>)&Invoke,
            (nint)(delegate* unmanaged<void*, uint*, int>)&GetFlags,
            (nint)(delegate* unmanaged<void*, void**, int>)&EnumSubCommands,
        ]);

    static void** Make(delegate* unmanaged<void*, Guid*, void**, int> query, delegate* unmanaged<void*, uint> addRef,
        delegate* unmanaged<void*, uint> release, ReadOnlySpan<nint> methods)
    {
        nint* memory = (nint*)NativeMemory.Alloc((nuint)(1 + 3 + methods.Length), (nuint)sizeof(nint));
        memory[0] = (nint)(memory + 1);
        memory[1] = (nint)query;
        memory[2] = (nint)addRef;
        memory[3] = (nint)release;
        methods.CopyTo(new Span<nint>(memory + 4, methods.Length));
        return (void**)memory;
    }

    // ---- what Windows calls the library for ----

    [UnmanagedCallersOnly(EntryPoint = "DllGetClassObject")]
    internal static int GetClassObject(Guid* classId, Guid* iid, void** result)
    {
        if (result == null) return E_POINTER;
        *result = null;
        if (classId == null || iid == null) return E_POINTER;
        if (*classId != s_class) return CLASS_E_CLASSNOTAVAILABLE;
        Module.StayLoaded();
        return Query(s_factory, IID_IClassFactory, iid, result);
    }

    [UnmanagedCallersOnly(EntryPoint = "DllCanUnloadNow")]
    internal static int CanUnloadNow() => Volatile.Read(ref s_out) == 0 ? S_OK : S_FALSE;

    // ---- IUnknown ----

    static int Query(void** self, in Guid own, Guid* iid, void** result)
    {
        if (result == null) return E_POINTER;
        *result = null;
        if (iid == null) return E_POINTER;
        if (*iid != own && *iid != IID_IUnknown) return E_NOINTERFACE;
        Interlocked.Increment(ref s_out);
        *result = self;
        return S_OK;
    }

    [UnmanagedCallersOnly] static int FactoryQueryInterface(void* self, Guid* iid, void** result) => Query(s_factory, IID_IClassFactory, iid, result);
    [UnmanagedCallersOnly] static int CommandQueryInterface(void* self, Guid* iid, void** result) => Query(s_command, IID_IExplorerCommand, iid, result);
    [UnmanagedCallersOnly] static uint AddRef(void* self) => (uint)Interlocked.Increment(ref s_out);
    [UnmanagedCallersOnly] static uint Release(void* self) => (uint)Interlocked.Decrement(ref s_out);

    // ---- IClassFactory ----

    [UnmanagedCallersOnly]
    static int CreateInstance(void* self, void* outer, Guid* iid, void** result)
    {
        if (result == null) return E_POINTER;
        *result = null;
        return outer != null ? CLASS_E_NOAGGREGATION : Query(s_command, IID_IExplorerCommand, iid, result);
    }

    [UnmanagedCallersOnly]
    static int LockServer(void* self, int on)
    {
        if (on != 0) Interlocked.Increment(ref s_out);
        else Interlocked.Decrement(ref s_out);
        return S_OK;
    }

    // ---- IExplorerCommand: nothing may throw into Windows ----

    [UnmanagedCallersOnly] static int GetTitle(void* self, void* items, char** name) => Text(Title, name);

    [UnmanagedCallersOnly]
    static int GetIcon(void* self, void* items, char** icon)
    {
        string? file = null;
        try { file = Module.Folder is { } folder ? Path.Combine(folder, Launcher.IconName) : null; }
        catch (Exception) { }
        return Text(file, icon);
    }

    [UnmanagedCallersOnly] static int GetToolTip(void* self, void* items, char** tip) => Text(null, tip);

    [UnmanagedCallersOnly]
    static int GetCanonicalName(void* self, Guid* name)
    {
        if (name == null) return E_POINTER;
        *name = s_class;
        return S_OK;
    }

    /// <summary>Shown unless it is turned off in Settings, or what was clicked is no file or folder of Windows (inside a .zip, on a camera).</summary>
    [UnmanagedCallersOnly]
    static int GetState(void* self, void* items, int okToBeSlow, uint* state)
    {
        if (state == null) return E_POINTER;
        *state = ECS_HIDDEN;
        try
        {
            if (StoreMenu.IsOn(StorePackageName.Family) && ItemList.Paths(items, 1) is [var first] && PhoneCommand.CanOffer(first)) *state = ECS_ENABLED;
        }
        catch (Exception) { }
        return S_OK;
    }

    [UnmanagedCallersOnly]
    static int Invoke(void* self, void* items, void* bindContext)
    {
        try
        {
            // One more than RShare's list holds: it says then that there are too many, and takes none.
            var paths = ItemList.Paths(items, PhoneServer.MaxOffers + 1);
            return paths.Count == 0 || Launcher.Start(paths) ? S_OK : E_FAIL;
        }
        catch (Exception) { return E_FAIL; }
    }

    [UnmanagedCallersOnly]
    static int GetFlags(void* self, uint* flags)
    {
        if (flags == null) return E_POINTER;
        *flags = ECF_DEFAULT;
        return S_OK;
    }

    [UnmanagedCallersOnly]
    static int EnumSubCommands(void* self, void** commands)
    {
        if (commands == null) return E_POINTER;
        *commands = null;
        return E_NOTIMPL;
    }

    /// <summary>A text the caller frees; none is "not implemented", which Windows takes as nothing to show.</summary>
    static int Text(string? text, char** result)
    {
        if (result == null) return E_POINTER;
        *result = null;
        if (text == null) return E_NOTIMPL;
        try { *result = (char*)Marshal.StringToCoTaskMemUni(text); }
        catch (OutOfMemoryException) { return E_FAIL; }
        return S_OK;
    }
}
