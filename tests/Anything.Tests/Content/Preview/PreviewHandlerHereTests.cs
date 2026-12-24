using System.Drawing;
using System.Runtime.InteropServices;
using Anything.Core;
using Anything.Preview.Interop;
using Xunit;
using static Anything.Tests.Content.Preview.PreviewFixtures;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// A previewer runs inside Rock Preview only when Windows has no process of its own for it: in here its faults are ours, and the
/// window waits for it.
/// </summary>
public sealed partial class PreviewHandlerHostTests
{
    [Fact]
    public void A_previewer_without_a_process_of_its_own_shows_the_file_in_here()
    {
        OnWindowThread(() =>
        {
            using var here = new Here(Guid.NewGuid());
            using var host = New();
            Assert.True(Goes(() => host.Loads(File1, here.Id, outOfProcess: false)), host.Error);
            Assert.Equal((1, File1, true, File1), (here.Asked, here.Path, here.Shows, host.LoadedPath));
            Assert.Equal(GetWindow(host.Handle, 5), here.Window);
            Assert.True(GetClientRect(here.Window, out var r));
            Assert.Equal(new Size(300, 200), new Size(r.Right, r.Bottom));
            host.Unload();
            Assert.Equal((false, null, 0), (here.Shows, host.LoadedPath, GetWindow(host.Handle, 5)));
        });
    }

    [Fact]
    public void One_that_may_only_run_outside_does_not_run_in_here()
    {
        OnWindowThread(() =>
        {
            using var here = new Here(Guid.NewGuid());
            using var host = New();
            Assert.False(Goes(() => host.Loads(File1, here.Id, outOfProcess: true)));
            Assert.Equal((0, "the previewer could not be started (0x80040154)", false), (here.Asked, host.Error, host.Started));
        });
    }

    /// <summary>Nor is that a time to try it in here: whatever is wrong with it would be wrong with Rock Preview, too.</summary>
    [Fact]
    public void One_whose_own_process_fails_does_not_run_in_here()
    {
        Guid failing = Start("nowhere +fails");
        OnWindowThread(() =>
        {
            using var here = new Here(failing);
            using var host = New();
            Assert.False(Goes(() => host.Loads(File1, failing, outOfProcess: false)));
            Assert.Equal((0, "the previewer could not be started (0x8007000E)", false), (here.Asked, host.Error, host.Started));
        });
    }

    /// <summary>
    /// Between processes Windows sees to it that a pointer is one to the interface that is called. In here nothing does: one to
    /// another interface of the shell item, and the previewer calls something else, which ends Rock Preview.
    /// </summary>
    [Fact]
    public void A_previewer_that_takes_a_shell_item_gets_a_pointer_to_just_that()
    {
        string path = _dir.File("some.file", [1]);
        OnWindowThread(() =>
        {
            using var native = new TakesItem();
            object its = Marshal.GetUniqueObjectForIUnknown(native.Pointer);
            string? error = null;
            using (var file = new GivenFile()) Assert.True(file.GiveTo(new(its), path, null, ref error), error);
            Marshal.FinalReleaseComObject(its);
            Assert.True(native.GotOne);
        });
    }

    /// <summary>A previewer of our own process, registered on this thread for its lifetime.</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    sealed class Here : IClassFactory, IPreviewHandler, IInitializeWithFile, IDisposable
    {
        readonly uint _cookie;
        public readonly Guid Id;
        public int Asked;
        public string? Path;
        public IntPtr Window;
        public bool Shows;

        public Here(Guid id)
        {
            Id = id;
            Marshal.ThrowExceptionForHR(CoRegisterClassObject(ref id, this, 1, 1, out _cookie));
        }

        public void Dispose() => CoRevokeClassObject(_cookie);

        public void CreateInstance(IntPtr outer, ref Guid type, out IntPtr made)
        {
            Asked++;
            IntPtr unknown = Marshal.GetIUnknownForObject(this);
            try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in type, out made)); }
            finally { Marshal.Release(unknown); }
        }

        public void LockServer(bool locked) { }
        public void Initialize(string path, uint mode) => Path = path;
        public void SetWindow(IntPtr window, ref RECT r) => Window = window;
        public void SetRect(ref RECT r) { }
        public void DoPreview() => Shows = true;
        public void Unload() => Shows = false;
        public void SetFocus() { }
        public void QueryFocus(out IntPtr window) => window = 0;
        public int TranslateAccelerator(ref MSG message) => 1;
    }

    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClassFactory
    {
        void CreateInstance(IntPtr outer, ref Guid type, out IntPtr made);
        void LockServer(bool locked);
    }

    /// <summary>One that isn't .NET's, by hand: it gets the very pointer that Rock Preview hands over.</summary>
    sealed class TakesItem : IDisposable
    {
        delegate int Query(IntPtr self, ref Guid type, out IntPtr its);
        delegate int Count(IntPtr self);
        delegate int Initialize(IntPtr self, IntPtr item, uint mode);

        static readonly Guid Unknown = new("00000000-0000-0000-C000-000000000046"), WithItem = new("7f73be3f-fb79-493c-a6c7-7ee14e245841"),
            ShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

        readonly Delegate[] _methods;
        public readonly IntPtr Pointer = Marshal.AllocHGlobal(5 * IntPtr.Size);
        public bool GotOne;

        public TakesItem()
        {
            _methods =
            [
                new Query((IntPtr self, ref Guid type, out IntPtr its) => (its = type == Unknown || type == WithItem ? self : 0) != 0 ? 0 : unchecked((int)0x80004002)),
                new Count(_ => 1), new Count(_ => 1),
                new Initialize((_, item, _) =>
                {
                    if (Marshal.QueryInterface(item, in ShellItem, out var its) != 0) return 0;
                    GotOne = its == item;
                    Marshal.Release(its);
                    return 0;
                })
            ];
            Marshal.WriteIntPtr(Pointer, Pointer + IntPtr.Size);
            for (int i = 0; i < _methods.Length; i++) Marshal.WriteIntPtr(Pointer, (i + 1) * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_methods[i]));
        }

        public void Dispose() { Marshal.FreeHGlobal(Pointer); GC.KeepAlive(_methods); }
    }

    [DllImport("ole32.dll")] static extern int CoRegisterClassObject(ref Guid type, [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);
    [DllImport("ole32.dll")] static extern int CoRevokeClassObject(uint cookie);
}
