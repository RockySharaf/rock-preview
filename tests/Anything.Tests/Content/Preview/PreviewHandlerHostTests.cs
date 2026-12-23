using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Anything.Core;
using Anything.Preview.Interop;
using Xunit;
using static Anything.Tests.Content.Preview.PreviewFixtures;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// A previewer in a program of its own (as Office's are) that stops answering must not take the window with it. The one here
/// is built by the compiler every Windows has, registers itself for its lifetime only, and stops at a chosen place.
/// </summary>
public sealed class PreviewHandlerHostTests : IDisposable
{
    const int Patience = 700, Short = 300;

    readonly TempFolder _dir = new();
    readonly List<Process> _programs = new();

    public void Dispose()
    {
        foreach (var p in _programs)
        {
            try { p.Kill(); p.WaitForExit(5000); } catch (InvalidOperationException) { }
            p.Dispose();
        }
        _dir.Dispose();
    }

    [Fact]
    public void A_file_shows_in_the_previewer_and_leaves_no_window_behind()
    {
        Guid previewer = Start("nowhere");
        OnWindowThread(() =>
        {
            using var host = New();
            for (int i = 0; i < 3; i++)
            {
                Assert.True(host.Load(@"C:\some\file.doc", previewer, outOfProcess: true, 20_000), host.Error);
                Assert.Equal(new Size(300, 200), Inside(host));
                host.Size = new Size(320 + i, 210);
                Assert.Equal(new Size(320 + i, 210), Inside(host));
                host.Unload();
                Assert.Null(Inside(host));
                host.Size = new Size(300, 200);
            }
        });
    }

    [Theory]
    [InlineData("create")]
    [InlineData("init")]
    [InlineData("window")]
    [InlineData("rect")]
    [InlineData("preview")]
    public void A_previewer_that_stops_answering_is_given_up_on(string place)
    {
        Guid stuck = Start(place), good = Start("nowhere");
        OnWindowThread(() =>
        {
            var host = New();
            // The first call may wait for the program to start; what counts is that the window comes back.
            Assert.False(Within(8000, () => host.Load(@"C:\some\file.doc", stuck, outOfProcess: true, Patience)));
            Assert.Equal("did not answer", host.Error);
            Assert.Equal(place != "create", host.Started);
            Assert.False(host.Busy);
            Assert.Null(Inside(host)); // its window is out of ours

            // The next file and the window itself are none the worse for it.
            Assert.True(Within(8000, () => host.Load(@"C:\some\other.doc", good, outOfProcess: true, 20_000)), host.Error);
            Assert.Equal(new Size(300, 200), Inside(host));
            Within(4000, () => { host.Dispose(); return true; });
        });
    }

    [Fact]
    public void One_that_stops_once_the_file_shows_does_not_hold_up_the_pane_or_its_closing()
    {
        Guid sizing = Start("rect 2"), leaving = Start("unload");
        OnWindowThread(() =>
        {
            var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", sizing, outOfProcess: true, 20_000), host.Error);
            Within(4000, () => { host.Size = new Size(400, 200); return true; });
            // Asked once, not again at every step while the user drags the edge.
            Within(1000, () => { for (int i = 0; i < 50; i++) host.Size = new Size(401 + i, 200); return true; });

            Assert.True(Within(12_000, () => host.Load(@"C:\some\file.doc", leaving, outOfProcess: true, 20_000)), host.Error);
            Within(6000, () => { host.Dispose(); return true; });
        });
    }

    [Theory]
    [InlineData(false, true, false, 15)]
    [InlineData(false, true, true, 15)]
    [InlineData(false, false, false, 60)] // nothing to show instead
    [InlineData(false, false, true, 15)]  // which it has not earned any more
    [InlineData(true, true, true, 60)]    // "Show original"
    public void Patience_depends_on_what_there_is_to_lose(bool askedFor, bool ownView, bool failedBefore, int seconds) =>
        Assert.Equal(seconds * 1000, PreviewHandlerRules.Patience(askedFor, ownView, failedBefore));

    [Fact]
    public void The_reason_is_told_in_plain_words()
    {
        Assert.Equal("Microsoft Word previewer: did not answer within 15 seconds",
            Anything.Preview.PreviewPane.HandlerFailedLine("Microsoft Word previewer", PreviewHandlerRules.NoAnswer(PreviewHandlerRules.PatienceMs)));
    }

    static PreviewHandlerHost New()
    {
        var host = new PreviewHandlerHost { Size = new Size(300, 200), ShortPatienceMs = Short };
        _ = host.Handle;
        return host;
    }

    static bool Within(int ms, Func<bool> what)
    {
        var clock = Stopwatch.StartNew();
        bool result = what();
        Assert.True(clock.ElapsedMilliseconds < ms, $"took {clock.ElapsedMilliseconds} ms");
        return result;
    }

    /// <summary>The size of the previewer's window inside the host; null when there is none.</summary>
    static Size? Inside(PreviewHandlerHost host)
    {
        IntPtr frame = GetWindow(host.Handle, 5), window = frame == 0 ? 0 : GetWindow(frame, 5);
        if (window == 0) { Assert.Equal(0, frame); return null; }
        Assert.True(GetClientRect(window, out var r));
        return new Size(r.Right, r.Bottom);
    }

    /// <summary>Starts a previewer that stops answering at a place ("rect 2": the second time it gets there); its class.</summary>
    Guid Start(string place)
    {
        var id = Guid.NewGuid();
        var p = Process.Start(new ProcessStartInfo(Program.Value, $"{id} {place}") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        _programs.Add(p);
        Assert.Equal("ready", p.StandardOutput.ReadLine());
        return id;
    }

    static readonly Lazy<string> Program = new(() =>
    {
        string folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "StandIns")).FullName;
        string source = Path.Combine(folder, "Previewer.cs"), exe = Path.Combine(folder, "Previewer.exe");
        File.WriteAllText(source, """
            using System;
            using System.Runtime.InteropServices;
            using System.Threading;
            using System.Windows.Forms;

            [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
            [ComImport, Guid("8895b1c6-b41f-4c1c-a562-0d564250836f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            public interface IPreviewHandler
            {
                void SetWindow(IntPtr window, ref RECT rect);
                void SetRect(ref RECT rect);
                void DoPreview();
                void Unload();
                void SetFocus();
                void QueryFocus(out IntPtr window);
                [PreserveSig] int TranslateAccelerator(IntPtr message);
            }
            [ComImport, Guid("b7d14566-0509-4cce-a71f-0a554233bd9b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            public interface IInitializeWithFile { void Initialize([MarshalAs(UnmanagedType.LPWStr)] string path, uint mode); }
            [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            public interface IClassFactory
            {
                void CreateInstance([MarshalAs(UnmanagedType.IUnknown)] object outer, ref Guid type, out IntPtr made);
                void LockServer(bool locked);
            }

            // Bound to the program's one thread, as Office's are.
            [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
            public class Previewer : StandardOleMarshalObject, IPreviewHandler, IInitializeWithFile
            {
                [DllImport("user32.dll", CharSet = CharSet.Unicode)]
                static extern IntPtr CreateWindowEx(uint ex, string type, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
                [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr window, int x, int y, int w, int h, bool repaint);
                [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr window);
                IntPtr _window;

                public void Initialize(string path, uint mode) { Program.At("init"); }
                public void SetWindow(IntPtr window, ref RECT r)
                {
                    _window = CreateWindowEx(0, "EDIT", "", 0x50000000, 0, 0, r.Right, r.Bottom, window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    Program.At("window");
                }
                public void SetRect(ref RECT r) { MoveWindow(_window, 0, 0, r.Right, r.Bottom, true); Program.At("rect"); }
                public void DoPreview() { Program.At("preview"); }
                public void Unload() { Program.At("unload"); DestroyWindow(_window); }
                public void SetFocus() { }
                public void QueryFocus(out IntPtr window) { window = IntPtr.Zero; }
                public int TranslateAccelerator(IntPtr message) { return 1; }
            }

            [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
            public class Factory : StandardOleMarshalObject, IClassFactory
            {
                public void CreateInstance(object outer, ref Guid type, out IntPtr made)
                {
                    Program.At("create");
                    IntPtr unknown = Marshal.GetIUnknownForObject(new Previewer());
                    try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref type, out made)); }
                    finally { Marshal.Release(unknown); }
                }
                public void LockServer(bool locked) { }
            }

            static class Program
            {
                [DllImport("ole32.dll")]
                static extern int CoRegisterClassObject(ref Guid type, [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);
                static string _place;
                static int _times;

                public static void At(string place)
                {
                    if (place == _place && --_times == 0) new ManualResetEventSlim().Wait();
                }

                [STAThread]
                static int Main(string[] args)
                {
                    _place = args[1];
                    _times = args.Length > 2 ? int.Parse(args[2]) : 1;
                    var end = new System.Threading.Timer(delegate { Environment.Exit(1); }, null, 120000, -1); // whatever happens to the test
                    Guid type = new Guid(args[0]);
                    uint cookie;
                    int hr = CoRegisterClassObject(ref type, new Factory(), 4, 1, out cookie);
                    Console.WriteLine(hr == 0 ? "ready" : "0x" + hr.ToString("X8"));
                    Application.Run();
                    GC.KeepAlive(end);
                    return 0;
                }
            }
            """);
        string csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using var p = Process.Start(new ProcessStartInfo(csc, $"/nologo /target:winexe /out:\"{exe}\" \"{source}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        string said = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, said);
        return exe;
    });

    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window, out RECT r);
}
