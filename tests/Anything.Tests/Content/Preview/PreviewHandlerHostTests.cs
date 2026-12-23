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
public sealed partial class PreviewHandlerHostTests : IDisposable
{
    const int Patience = 700, Short = 300;

    readonly TempFolder _dir = new();
    readonly List<Process> _programs = new();

    /// <summary>Both programs measure in the same pixels then, however the screen is scaled. (WPF, used by other tests, would
    /// turn this on in the middle.)</summary>
    static PreviewHandlerHostTests() => SetProcessDPIAware();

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
            Assert.True(host.Started); // one that only starts slowly isn't one that can't be started: the next file may try it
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
    [InlineData("later")]  // by itself
    [InlineData("rect 2")] // when the pane changes its size
    public void One_that_hangs_while_it_shows_is_taken_out_of_the_window_and_given_up_on(string place)
    {
        Guid hanging = Start(place), good = Start("nowhere");
        OnWindowThread(() =>
        {
            using var form = new Form();
            var host = New(giveUp: 3500);
            form.Controls.Add(host);
            int stopped = 0;
            host.Stopped += (_, _) => stopped++;
            Assert.True(host.Load(@"C:\some\file.doc", hanging, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Assert.True(SharesInput(host, window));
            host.Size = new Size(400, 200);

            Pump(() => !SharesInput(host, window), 5000);
            Assert.False(SharesInput(host, window)); // a click on it would hold up those beside it
            Assert.NotNull(Inside(host));

            Pump(() => Inside(host) == null, 5000);
            Assert.Null(Inside(host));
            Assert.True(IsWindow(window));
            Assert.NotNull(host.LoadedPath); // it may still come round
            Assert.Equal(0, stopped);

            Pump(() => stopped > 0, 6000);
            Assert.Equal((1, "stopped answering"), (stopped, host.Error));
            Assert.Null(host.LoadedPath);

            Assert.True(Within(8000, () => host.Load(@"C:\some\other.doc", good, outOfProcess: true, 20_000)), host.Error);
            Pump(() => stopped > 1, 1500);
            Assert.Equal(1, stopped);
            Assert.Equal(new Size(400, 200), Inside(host));
        });
    }

    [Fact]
    public void One_that_answers_again_goes_on_showing()
    {
        Guid slow = Start("rect 2 900"), slower = Start("later 1 4000");
        OnWindowThread(() =>
        {
            using var host = New();
            host.Stopped += (_, _) => Assert.Fail("given up on");
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            Within(850, () => { host.Size = new Size(400, 200); return true; });
            host.Size = new Size(450, 200); // nobody told it: it is not asked while it doesn't answer
            Assert.NotEqual(new Size(450, 200), Inside(host));
            Pump(() => Inside(host) == new Size(450, 200), 6000);
            Assert.Equal(new Size(450, 200), Inside(host));

            Assert.True(host.Load(@"C:\some\file.doc", slower, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => Inside(host) == null, 4000);
            Assert.Null(Inside(host)); // put aside
            Within(200, () => { host.Size = new Size(460, 210); return true; });
            Pump(() => Inside(host) == new Size(460, 210), 6000);
            Assert.Equal(new Size(460, 210), Inside(host));
            Assert.Equal(window, Window(host));
            Assert.True(SharesInput(host, window));
        });
    }

    [Fact]
    public void One_left_behind_puts_its_file_away_once_it_answers_again()
    {
        Guid slow = Start("later 1 3500"), good = Start("nowhere");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => !SharesInput(host, window), 3000);
            Assert.True(Within(2000, () => host.Load(@"C:\some\other.doc", good, outOfProcess: true, 20_000)), host.Error); // no waiting for it
            Assert.True(IsWindow(window));
            Pump(() => !IsWindow(window), 10_000); // it destroys its window when it is told to unload
            Assert.False(IsWindow(window));
            Assert.Equal(new Size(300, 200), Inside(host));
        });
    }

    [Fact]
    public void One_whose_program_ends_is_noticed()
    {
        Guid previewer = Start("nowhere");
        OnWindowThread(() =>
        {
            using var host = New();
            int stopped = 0;
            host.Stopped += (_, _) => stopped++;
            Assert.True(host.Load(@"C:\some\file.doc", previewer, outOfProcess: true, 20_000), host.Error);
            Pump(() => stopped > 0, 1200);
            Assert.Equal(0, stopped);
            _programs[^1].Kill();
            Pump(() => stopped > 0, 5000);
            Assert.Equal((1, "closed while it showed the file"), (stopped, host.Error));
            Assert.Null(Inside(host));
        });
    }

    [Fact]
    public void A_window_that_never_answers_deep_inside_a_previewer_is_no_sign_of_trouble()
    {
        Guid previewer = Start("mute");
        OnWindowThread(() =>
        {
            using var host = New(giveUp: 1000);
            host.Stopped += (_, _) => Assert.Fail("given up on");
            Assert.True(host.Load(@"C:\some\file.doc", previewer, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => GetWindow(window, 5) != 0, 3000);
            Assert.NotEqual(0, GetWindow(window, 5));
            Pump(() => false, 3500);
            Assert.True(SharesInput(host, window));
            Within(3000, () => { host.Unload(); return true; });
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

    static PreviewHandlerHost New(int giveUp = 20_000, PreviewHandlerHost.HangRules? hang = null)
    {
        var host = new PreviewHandlerHost { Size = new Size(300, 200), ShortPatienceMs = Short, Hang = hang ?? new(200, 700, 200, 2000, giveUp) };
        _ = host.Handle;
        return host;
    }

    static void Pump(Func<bool> until, int ms)
    {
        for (var clock = Stopwatch.StartNew(); !until() && clock.ElapsedMilliseconds < ms; Thread.Sleep(10)) Application.DoEvents();
    }

    /// <summary>The previewer's window inside the host.</summary>
    static IntPtr Window(PreviewHandlerHost host) => GetWindow(GetWindow(host.Handle, 5), 5);

    /// <summary>Whether that window's program has the keyboard and the mouse in common with the host: then both have the same focus.</summary>
    static bool SharesInput(PreviewHandlerHost host, IntPtr window)
    {
        SetFocus(host.Handle);
        Assert.Equal(host.Handle, GetFocus());
        var info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        Assert.True(GetGUIThreadInfo(GetWindowThreadProcessId(window, 0), ref info));
        return info.Focus == host.Handle;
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

    /// <summary>
    /// Starts a previewer that stops answering at a place ("rect 2": the second time it gets there; "rect 2 900": for 900
    /// milliseconds; "later 5": by itself, half a second after it showed the file; "told": when its window gets message 0x8000;
    /// "... waits": but answers calls and sent messages meanwhile); its class.
    /// </summary>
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
        const string code = """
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
                    new Left().AssignHandle(_window);
                    Program.At("window");
                    if (Program.Place == "mute") new Thread(delegate()
                    {
                        CreateWindowEx(0, "EDIT", "", 0x50000000, 5, 5, 20, 20, _window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        Thread.Sleep(-1);
                    }).Start();
                }
                public void SetRect(ref RECT r) { MoveWindow(_window, 0, 0, r.Right, r.Bottom, true); Program.At("rect"); }
                public void DoPreview()
                {
                    Program.At("preview");
                    var later = new System.Windows.Forms.Timer { Interval = Program.Place == "left" ? 10 : 100 };
                    later.Tick += delegate { Program.At("later"); if (Program.Leaving) Program.At("left"); };
                    later.Start();
                }
                public void Unload() { Program.At("unload"); if (Program.Place != "mute") DestroyWindow(_window); }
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

            class Told : IMessageFilter
            {
                public bool PreFilterMessage(ref Message m) { if (m.Msg == 0x8000) Program.At("told"); return m.Msg == 0x8000; }
            }

            // "left": stops in the very moment its window has lost the focus.
            class Left : NativeWindow
            {
                protected override void WndProc(ref Message m)
                {
                    base.WndProc(ref m);
                    if (m.Msg != 8 || Program.Place != "left") return;
                    Program.Leaving = true;
                    Thread.Sleep(20); // a timer's message is due by then, and there is more for the mouse
                }
            }

            static class Program
            {
                public static bool Leaving;
                [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
                [DllImport("ole32.dll")]
                static extern int CoRegisterClassObject(ref Guid type, [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);
                public static string Place { get { return _place; } }
                static string _place;
                static int _times, _ms;
                static bool _waits;

                public static void At(string place)
                {
                    if (place != _place || --_times != 0) return;
                    if (_waits) new ManualResetEventSlim().Wait(_ms); // answers calls and sent messages meanwhile, as .NET does there
                    else Thread.Sleep(_ms);
                }

                [STAThread]
                static int Main(string[] args)
                {
                    SetProcessDPIAware(); // as the tests are
                    if (args[0] == "window") // another program's window, for the tests with a real mouse
                    {
                        Application.Run(new Form { TopMost = true, StartPosition = FormStartPosition.Manual, Bounds = new System.Drawing.Rectangle(150, 560, 300, 120), Text = "other" });
                        return 0;
                    }
                    _waits = args[args.Length - 1] == "waits";
                    if (_waits) Array.Resize(ref args, args.Length - 1);
                    _place = args[1];
                    _times = args.Length > 2 ? int.Parse(args[2]) : 1;
                    _ms = args.Length > 3 ? int.Parse(args[3]) : -1;
                    var end = new System.Threading.Timer(delegate { Environment.Exit(1); }, null, 120000, -1); // whatever happens to the test
                    Guid type = new Guid(args[0]);
                    uint cookie;
                    int hr = CoRegisterClassObject(ref type, new Factory(), 4, 1, out cookie);
                    Application.AddMessageFilter(new Told());
                    Console.WriteLine(hr == 0 ? "ready" : "0x" + hr.ToString("X8"));
                    Application.Run();
                    GC.KeepAlive(end);
                    return 0;
                }
            }
            """;
        // Runs of the tests that go on at the same time share it.
        string folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "StandIns")).FullName;
        string exe = Path.Combine(folder, $"Previewer-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)))[..12]}.exe");
        if (File.Exists(exe)) return exe;
        string source = Path.Combine(folder, $"{Environment.ProcessId}.cs"), made = Path.ChangeExtension(source, ".exe");
        File.WriteAllText(source, code);
        string csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using var p = Process.Start(new ProcessStartInfo(csc, $"/nologo /target:winexe /out:\"{made}\" \"{source}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        string said = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, said);
        try { File.Move(made, exe); } catch (IOException) when (File.Exists(exe)) { File.Delete(made); }
        File.Delete(source);
        return exe;
    });

    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window, out RECT r);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetFocus();
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo { public int Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret; public RECT CaretRect; }
}
