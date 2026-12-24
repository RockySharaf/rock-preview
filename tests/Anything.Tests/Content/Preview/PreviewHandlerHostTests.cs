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
                Pump(() => Inside(host) == new Size(320 + i, 210), 1000);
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
            // Asked once, not again at every step while the user drags the edge: that would take minutes.
            Within(4000, () => { for (int i = 0; i < 50; i++) host.Size = new Size(401 + i, 200); return true; });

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
            Within(100, () => { host.Size = new Size(400, 200); return true; });
            Pump(() => Inside(host) == new Size(400, 200), 500);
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
            Pump(() => SharesInput(host, window), 2000);
            Assert.True(SharesInput(host, window));
        });
    }

    [Theory]
    [InlineData(900)]  // for as long as it takes to ask it once,
    [InlineData(1800)] // twice,
    [InlineData(1200)] // or something between
    public void One_that_is_busy_again_and_again_is_not_given_up_on(int ms)
    {
        Guid busy = Start($"later 1 {ms} +again"); // as one that goes on loading behind its first page
        OnWindowThread(() =>
        {
            using var host = New(giveUp: 4000);
            host.Stopped += (_, _) => Assert.Fail("given up on");
            Assert.True(host.Load(@"C:\some\file.doc", busy, outOfProcess: true, 20_000), host.Error);
            Pump(() => false, 9000);
            Assert.NotNull(host.LoadedPath);
        });
    }

    [Fact]
    public void One_that_is_slow_with_each_new_size_is_told_it_only_once()
    {
        Guid slow = Start("rect 2 900 +again");
        OnWindowThread(() =>
        {
            using var host = New();
            host.Stopped += (_, _) => Assert.Fail("given up on");
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            host.Size = new Size(400, 200);
            Pump(() => Inside(host) == new Size(400, 200), 500);
            host.Size = new Size(410, 200); // while it doesn't answer
            Pump(() => Inside(host) == new Size(410, 200), 6000);
            Assert.Equal(new Size(410, 200), Inside(host));
            Pump(() => false, 2500);
            Assert.Equal(3, GetPropW(window, "Told")); // the first one, and these two
            Assert.NotNull(host.LoadedPath);
        });
    }

    [Fact]
    public void A_new_size_that_comes_from_another_program_reaches_the_previewer_as_well()
    {
        Guid previewer = Start("nowhere");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", previewer, outOfProcess: true, 20_000), host.Error);
            IntPtr window = host.Handle;
            var other = Task.Run(() => SetWindowPos(window, 0, 0, 0, 420, 200, 0x16)); // Windows lets us call nobody while we deal with it
            Pump(() => Inside(host) == new Size(420, 200), 5000);
            Assert.True(other.IsCompleted);
            Assert.Equal(new Size(420, 200), Inside(host));
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("+three")]
    [InlineData("+owned")]
    [InlineData("+three+owned")]
    public void After_a_hang_the_ties_are_as_before_and_none_outlives_the_preview(string windows)
    {
        Guid slow = Start("later 8 2500 " + windows);
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            uint its = ThreadOf(window), ours = ThreadOf(host.Handle);
            int before = Ties(its, ours);
            Assert.Equal((windows.Contains("three") ? 3 : 1) + (windows.Contains("owned") ? 1 : 0), before);
            SetFocus(window); // ours owns its window for the keyboard now
            Pump(() => false, 200);
            Pump(() => !SharesInput(host, window), 4000);
            Assert.False(SharesInput(host, window));
            Pump(() => SharesInput(host, window), 6000);
            Assert.True(SharesInput(host, window));
            Assert.Equal(before, Ties(its, ours));
            host.Unload();
            Pump(() => !IsWindow(window), 3000);
            Assert.Equal(0, Ties(its, ours));
        });
    }

    [Fact]
    public void One_that_has_a_new_window_after_the_hang_is_tied_by_that_one()
    {
        Guid slow = Start("later 8 2500 +replaces");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr before = Window(host);
            Pump(() => !SharesInput(host, before), 4000);
            Pump(() => !IsWindow(before) && Window(host) != 0, 6000);
            IntPtr window = Window(host);
            Assert.False(IsWindow(before));
            Assert.NotEqual(0, window);
            Pump(() => SharesInput(host, window), 3000);
            Assert.True(SharesInput(host, window));
            Pump(() => false, 500);
            Assert.Equal(1, Ties(ThreadOf(window), ThreadOf(host.Handle)));
        });
    }

    [Fact]
    public void One_that_leaves_its_window_to_us_leaves_no_tie()
    {
        Guid previewer = Start("nowhere +leaves");
        OnWindowThread(() =>
        {
            using var host = New();
            for (int i = 0; i < 3; i++)
            {
                Assert.True(host.Load(@"C:\some\file.doc", previewer, outOfProcess: true, 20_000), host.Error);
                uint its = ThreadOf(Window(host)), ours = ThreadOf(host.Handle);
                Assert.Equal(1, Ties(its, ours));
                host.Unload();
                Assert.Equal(0, Ties(its, ours));
            }
        });
    }

    [Theory]
    [InlineData("+late")]
    [InlineData("+swaps")] // while the next one is being loaded
    public void The_next_file_keeps_the_keyboard_when_the_window_of_the_one_before_goes_late(string goes)
    {
        Guid slow = Start("later 3 2500 " + goes);
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr before = Window(host);
            Pump(() => !SharesInput(host, before), 4000);
            Assert.True(host.Load(@"C:\some\other.doc", slow, outOfProcess: true, 20_000), host.Error);
            if (goes != "+late") Assert.False(IsWindow(before)); // (on a slow PC that one may have gone by now as well)
            IntPtr window = Window(host);
            Pump(() => !IsWindow(before), 3000);
            Assert.False(IsWindow(before));
            Pump(() => SharesInput(host, window), 1000);
            Assert.True(SharesInput(host, window));
            uint its = ThreadOf(window), ours = ThreadOf(host.Handle);
            Assert.Equal(1, Ties(its, ours));
            host.Unload();
            Pump(() => !IsWindow(window), 3000);
            Assert.Equal(0, Ties(its, ours));
        });
    }

    [Fact]
    public void Two_panes_with_one_program_that_hangs_get_on_without_each_other()
    {
        Guid slow = Start("later 8 3000"), good = Start("nowhere");
        OnWindowThread(() =>
        {
            using PreviewHandlerHost one = New(), other = New();
            Assert.True(one.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), one.Error);
            Assert.True(other.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), other.Error);
            IntPtr window = Window(other);
            uint its = ThreadOf(window), ours = ThreadOf(other.Handle);
            Assert.Equal((2, its), (Ties(its, ours), ThreadOf(Window(one))));
            Pump(() => !SharesInput(other, window), 4000);
            Pump(() => false, 900); // both have noticed
            Assert.True(one.Load(@"C:\some\other.doc", good, outOfProcess: true, 20_000), one.Error);
            Assert.False(SharesInput(other, window));
            Pump(() => SharesInput(other, window), 6000);
            Pump(() => false, 500);
            Assert.Equal(1, Ties(its, ours));
            other.Unload();
            Pump(() => !IsWindow(window), 3000);
            Assert.Equal(0, Ties(its, ours));
        });
    }

    [Fact]
    public void A_pane_that_noticed_nothing_gets_its_tie_back_when_the_one_that_cut_it_has_moved_on()
    {
        Guid slow = Start("later 8 2500"), good = Start("nowhere");
        OnWindowThread(() =>
        {
            using PreviewHandlerHost one = New(), other = New(hang: new(AskMs: 100_000, WatchMs: 200));
            Assert.True(one.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), one.Error);
            Assert.True(other.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), other.Error);
            IntPtr window = Window(other);
            uint its = ThreadOf(window), ours = ThreadOf(other.Handle);
            Pump(() => !SharesInput(other, window), 4000);
            Assert.False(SharesInput(other, window));
            Assert.True(one.Load(@"C:\some\other.doc", good, outOfProcess: true, 20_000), one.Error);
            Assert.False(SharesInput(other, window));
            Pump(() => SharesInput(other, window), 6000);
            Pump(() => false, 300);
            Assert.Equal(1, Ties(its, ours));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_one_pane_keeps_cut_another_ties_again_once_that_one_has_gone_or_its_own_was_clicked(bool clicked)
    {
        Guid told = Start("told 1 1200");
        OnWindowThread(() =>
        {
            using var host = New(hang: new(AskMs: 100_000, WatchMs: 100));
            Assert.True(host.Load(@"C:\some\file.doc", told, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            using var tie = new InputTie(GetWindow(host.Handle, 5), 20, 100); // as another pane's would be, which notices first
            PostMessageW(window, 0x8000, 0, 0);
            Thread.Sleep(400);
            Assert.False(SharesInput(host, window));
            Pump(() => InputTie.Answers(window, 50), 3000);
            Pump(() => SharesInput(host, window), 1000);
            Assert.False(SharesInput(host, window));
            if (clicked) _ = Task.Run(() => SendMessageW(host.Handle, 0x210, 0x201, 0)); // so Windows tells of one in the previewer's window
            else tie.Dispose();
            Pump(() => SharesInput(host, window), 3000);
            Assert.Equal(1, Ties(ThreadOf(window), ThreadOf(host.Handle)));
        });
    }

    [Fact]
    public void The_keyboard_comes_back_to_the_pane_it_was_in_and_never_goes_to_another()
    {
        Guid slow = Start("later 12 2500");
        OnWindowThread(() =>
        {
            using PreviewHandlerHost one = New(), other = New();
            Assert.True(other.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), other.Error); // so it is the first to notice
            Assert.True(one.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), one.Error);
            ComesBack(Window(one), () => Assert.NotEqual(other.Handle, GetFocus()));
        });
    }

    [Fact]
    public void The_keyboard_comes_back_to_a_third_programs_window_when_the_one_around_it_hung()
    {
        Guid slow = Start("later 12 2500 +inner");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => GetWindow(window, 5) != 0, 1000);
            ComesBack(GetWindow(window, 5), () => { });
        });
    }

    [Fact]
    public void What_is_cut_between_a_previewer_and_a_program_elsewhere_does_not_keep_the_keyboard_from_it()
    {
        Guid slow = Start("later 12 2500");
        uint its = (uint)_programs[^1].Threads.Cast<ProcessThread>().MinBy(thread => thread.StartTime)!.Id;
        OnWindowThread(() =>
        {
            // By another pane, which has the previewer's window inside a third program's, as with Office, and still loads its file.
            using var elsewhere = new InputTie(0, 100_000, 100_000, loading: true);
            lock (InputTie.Untied) InputTie.Untied[(its, 4)] = [elsewhere];
            try
            {
                using var host = New();
                Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
                Assert.Equal(its, ThreadOf(Window(host)));
                ComesBack(Window(host), () => { });
            }
            finally { lock (InputTie.Untied) InputTie.Untied.Remove((its, 4)); }
        });
    }

    /// <summary>Gives a window the keyboard and waits until it was taken from it and given back.</summary>
    static void ComesBack(IntPtr window, Action meanwhile)
    {
        HasFocus(window);
        bool taken = false;
        Pump(() =>
        {
            meanwhile();
            taken |= GetFocus() != window;
            return taken && GetFocus() == window;
        }, 9000);
        Assert.True(taken);
        Assert.Equal(window, GetFocus());
    }

    [Fact]
    public void A_click_is_held_against_the_previewer_that_hangs_and_not_another_panes()
    {
        Guid good = Start("nowhere"), told = Start("told 1 3500");
        OnWindowThread(() =>
        {
            using PreviewHandlerHost one = New(), other = New(hang: new(AskMs: 100_000)); // nothing but the click tells
            Assert.True(one.Load(@"C:\some\file.doc", good, outOfProcess: true, 20_000), one.Error);
            Assert.True(other.Load(@"C:\some\file.doc", told, outOfProcess: true, 20_000), other.Error);
            IntPtr well = Window(one), hanging = Window(other);
            SetFocus(hanging);
            PostMessageW(hanging, 0x8000, 0, 0);
            Thread.Sleep(200);
            PostMessageW(one.Handle, 0x201, 0, 0);
            PostMessageW(one.Handle, 0x202, 0, 0);
            Within(2000, () => { Application.DoEvents(); SetFocus(one.Handle); return true; });
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 2200; Thread.Sleep(10))
            {
                Assert.True(SharesInput(one, well));
                Assert.False(SharesInput(other, hanging));
                Application.DoEvents();
            }
        });
    }

    [Fact]
    public void A_tie_that_is_cut_stays_cut_for_as_long_as_the_program_hangs()
    {
        Guid hanging = Start("later 5 2500 +inner +both"); // two of them, so that asking them goes on for a while after the first cut
        OnWindowThread(() =>
        {
            using var host = New(hang: new(AskMs: 100_000)); // the one here asks instead
            Assert.True(host.Load(@"C:\some\file.doc", hanging, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => GetWindow(window, 5) != 0, 3000);
            using var tie = new InputTie(GetWindow(host.Handle, 5), 20, 100);
            Stopwatch? cut = null;
            for (var clock = Stopwatch.StartNew(); (cut?.ElapsedMilliseconds ?? 0) < 1500 && clock.ElapsedMilliseconds < 6000; tie.Look())
                for (var pause = Stopwatch.StartNew(); pause.ElapsedMilliseconds < 10;)
                {
                    bool shares = SharesInput(host, window);
                    Assert.False(shares && cut != null, $"tied again after {cut?.ElapsedMilliseconds} ms");
                    if (!shares) cut ??= Stopwatch.StartNew();
                }
            Assert.NotNull(cut);
        });
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("+elsewhere", 2)] // it has a window in one that isn't in ours, too
    public void A_third_program_that_hangs_inside_the_previewer_is_cut_off_alone(string more, int ties)
    {
        Guid previewer = Start("inner 20 2500 +inner" + more);
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", previewer, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => GetWindow(window, 5) != 0, 3000);
            IntPtr inner = GetWindow(window, 5);
            Assert.NotEqual(ThreadOf(window), ThreadOf(inner));
            Assert.True(SharesInput(host, inner));
            Pump(() => !SharesInput(host, inner), 6000);
            Assert.False(SharesInput(host, inner));
            Assert.True(SharesInput(host, window));
            Pump(() => SharesInput(host, inner), 6000);
            Assert.True(SharesInput(host, inner));
            Assert.Equal((ties, 0), (Ties(ThreadOf(inner), ThreadOf(window)), Ties(ThreadOf(inner), ThreadOf(host.Handle))));
        });
    }

    [Fact]
    public void The_hotkey_does_not_wait_for_a_previewer_that_hangs()
    {
        Guid told = Start("told 1 4000");
        OnWindowThread(() =>
        {
            using var host = New(hang: new(AskMs: 100_000)); // nothing else notices it
            Assert.True(host.Load(@"C:\some\file.doc", told, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            SetFocus(window);
            Assert.Equal(window, GetFocus());
            PostMessageW(window, 0x8000, 0, 0);
            Thread.Sleep(200);
            PostMessageW(host.Handle, 0x312, 0, 0); // what it does then is take the focus
            Within(2000, () => { Application.DoEvents(); SetFocus(host.Handle); return true; });
            Assert.Equal(host.Handle, GetFocus());
        });
    }

    [Theory]
    [InlineData(0x201)] // a click beside it,
    [InlineData(0x206)] // the second half of a double one,
    [InlineData(0x312)] // or the hotkey
    public void Nothing_waits_for_a_previewer_that_hangs_as_it_loses_the_keyboard(int message)
    {
        Guid slow = Start("loses 1 2500");
        OnWindowThread(() =>
        {
            using var host = New(hang: new(AskMs: 100_000)); // nothing else notices it
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            HasFocus(window);
            PostMessageW(host.Handle, (uint)message, 0, 0);
            Within(1500, () => { Application.DoEvents(); SetFocus(host.Handle); return true; });
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 1500; Thread.Sleep(10)) Within(1000, () => { Application.DoEvents(); return true; });
            Assert.Equal(host.Handle, GetFocus());
            Pump(() => InputTie.Answers(window, 100) && FocusOf(ThreadOf(window)) == 0, 5000);
            Assert.Equal((1, 0), (GetPropW(window, "Lost"), FocusOf(ThreadOf(window))));
            Pump(() => false, 1000);
            Assert.Equal(0, Ties(ThreadOf(window), ThreadOf(host.Handle))); // the user hasn't come back
            host.Touch();
            Pump(() => SharesInput(host, window), 3000);
            Assert.Equal(1, Ties(ThreadOf(window), ThreadOf(host.Handle)));
        });
    }

    [Fact]
    public void A_click_that_takes_no_keyboard_leaves_it_to_the_previewer()
    {
        Guid good = Start("nowhere");
        OnWindowThread(() =>
        {
            using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-30_000, -30_000) };
            using var host = New();
            var had = new List<IntPtr>();
            using var label = new Clicks { At = () => had.Add(GetFocus()) };
            form.Controls.AddRange([host, label]);
            _ = form.Handle;
            Assert.True(host.Load(@"C:\some\file.doc", good, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            HasFocus(window);
            IntPtr lost = GetPropW(window, "Lost");
            for (int times = 0; times < 5; times++)
            {
                PostMessageW(label.Handle, 0x201, 0, 0);
                PostMessageW(label.Handle, 0x202, 0, 0);
                Pump(() => label.Heard.Count == 2 * times + 2 && GetFocus() == window, 1000);
                Assert.Equal(window, GetFocus());
                Assert.Equal(1, Ties(ThreadOf(window), ThreadOf(host.Handle)));
            }
            Assert.Equal((10, lost), (label.Heard.Count, GetPropW(window, "Lost")));
            Assert.All(had, focus => Assert.Equal(0, focus)); // it was cut each time the click arrived
        });
    }

    [Theory]
    [InlineData("201 202 201 202", "201 202 203 202")]
    [InlineData("204 205 204 205", "204 205 206 205")]
    [InlineData("201 202 204 205", "201 202 204 205")]
    [InlineData("201 202 201 202 203 202 201 202", "201 202 203 202 201 202 203 202")] // Windows begins to count at the second one
    [InlineData("203 202 201 202 203 202", "203 202 201 202 203 202")] // the first half of that one was before the previewer had the keyboard
    [InlineData("201 202 201 202", "201 202 201 202", 5)] // too far apart
    [InlineData("201 202 201 202", "201 202 201 202", 0, 700)] // too late
    [InlineData("201 202 201 202", "201 202 201 202", 0, 0, false)]
    public void A_double_click_is_one_whatever_was_cut_at_its_first_half(string comes, string arrives, int apart = 0, int wait = 0, bool hasFocus = true)
    {
        Guid good = Start("nowhere");
        OnWindowThread(() =>
        {
            using var host = New();
            using var beside = new Clicks { Takes = true };
            Assert.True(host.Load(@"C:\some\file.doc", good, outOfProcess: true, 20_000), host.Error);
            if (hasFocus) HasFocus(Window(host));
            else SetFocus(beside.Handle);
            int at = 50;
            foreach (string message in comes.Split(' '))
            {
                PostMessageW(beside.Handle, Convert.ToUInt32(message, 16), 0, at << 16 | at);
                Application.DoEvents();
                if (message is not ("202" or "205")) continue;
                at += apart;
                Thread.Sleep(wait);
            }
            Assert.Equal(arrives, string.Join(" ", beside.Heard.Select(message => message.ToString("X"))));
        });
    }

    /// <summary>What hears of clicks, and may take the keyboard with them.</summary>
    sealed class Clicks : Control
    {
        public readonly List<int> Heard = new();
        public bool Takes;
        public Action At = () => { };
        public Clicks() => _ = Handle;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg is < 0x201 or > 0x209) { base.WndProc(ref m); return; }
            Heard.Add(m.Msg);
            At();
            if (Takes) SetFocus(Handle);
        }
    }

    /// <summary>Gives a window the keyboard, and has its program deal with that. (It may wait two seconds for Windows' text input the
    /// first time, on a desktop without its program, ctfmon.)</summary>
    static void HasFocus(IntPtr window)
    {
        Pump(() => { SetFocus(window); return GetFocus() == window && InputTie.Answers(window, 100); }, 8000);
        Assert.Equal(window, GetFocus());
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
        Guid previewer = Start("nowhere +mute");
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

    [Fact]
    public void Windows_that_never_answer_deep_inside_a_previewer_do_not_keep_it_waiting_after_a_hang()
    {
        Guid slow = Start("later 12 2500 +mute");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(@"C:\some\file.doc", slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => !SharesInput(host, window), 5000);
            Assert.False(SharesInput(host, window));
            Pump(() => InputTie.Answers(window, 50), 5000);
            Pump(() => SharesInput(host, window), 2000);
            Assert.True(SharesInput(host, window));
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

    /// <summary>A host for a preview. Unless told otherwise (<paramref name="settle"/>), it takes a previewer at its word when that says
    /// the file is loaded: so one that hangs later does it with the ties as Windows makes them.</summary>
    static PreviewHandlerHost New(int giveUp = 20_000, PreviewHandlerHost.HangRules? hang = null, HandlerMemory? memory = null, int settle = 0, int patience = Short)
    {
        hang = (hang ?? new(200, 700, 200, 2000, giveUp)) with { SettleMs = settle };
        var host = new PreviewHandlerHost { Size = new Size(300, 200), ShortPatienceMs = patience, Hang = hang, Memory = memory ?? new() };
        _ = host.Handle;
        return host;
    }

    static void Pump(Func<bool> until, int ms)
    {
        for (var clock = Stopwatch.StartNew(); !until() && clock.ElapsedMilliseconds < ms; Thread.Sleep(10)) Application.DoEvents();
    }

    static uint ThreadOf(IntPtr window) => GetWindowThreadProcessId(window, 0);

    /// <summary>How often the input of a previewer's thread is tied to ours: by a window that ours owns, say, or by one in a frame. (To the
    /// frame's thread Windows ties it once for each of them, and that one is to be tied to ours once or not at all.)</summary>
    static int Ties(uint thread, uint with)
    {
        int ties = Direct(thread, with);
        foreach (var frame in PreviewFrames.Mine())
        {
            var (its, ours) = frame.Threads;
            if (ours != with || Direct(its, ours) is var own && own == 0) continue;
            Assert.Equal((1, false), (own, frame.Left));
            ties += Direct(thread, its);
        }
        return ties;

        static int Direct(uint thread, uint with)
        {
            int ties = 0;
            while (AttachThreadInput(thread, with, false)) ties++;
            for (int i = 0; i < ties; i++) AttachThreadInput(thread, with, true);
            return ties;
        }
    }

    /// <summary>The previewer's window inside the host.</summary>
    static IntPtr Window(PreviewHandlerHost host) => GetWindow(GetWindow(host.Handle, 5), 5);

    /// <summary>Whether that window's program has the keyboard and the mouse in common with the host: then both have the same focus.</summary>
    static bool SharesInput(PreviewHandlerHost host, IntPtr window)
    {
        SetFocus(host.Handle);
        Assert.Equal(host.Handle, GetFocus());
        return FocusOf(ThreadOf(window)) == host.Handle;
    }

    static IntPtr FocusOf(uint thread)
    {
        var info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        Assert.True(GetGUIThreadInfo(thread, ref info));
        return info.Focus;
    }

    static bool Within(int ms, Func<bool> what)
    {
        long from = Ran.Value();
        bool result = what();
        long took = Ran.Value() - from;
        Assert.True(took < ms, $"took {took} ms");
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
    /// milliseconds, "... +again" for as long every time from then on; "later 5": by itself, half a second after it showed the file,
    /// "shown": at once; "loses": as its window hears that it loses the keyboard (it counts that in "Lost"), "left": right after that; "told": when its window gets message 0x8000; "click": in the middle of a click in there, with "+shy" none
    /// activates its window; "pressed": as its window has heard of the press, but not of the release; "wheel": at a turn of the mouse wheel over it; "... waits": but answers calls and sent messages meanwhile; "+three": it has three windows in the frame,
    /// "+owned": one that ours owns and that can be seen, "+tip": one that can't, "+inner": another thread's in its own, "+both": which
    /// hangs when it does; "+replaces": it has a new window after the hang; "+mute": four threads that never answer have windows in its
    /// own; "+elsewhere": the other thread has a window in another one of its own; "+focus": it gives its windows the keyboard as it loads,
    /// "+hidden": one of its own that nobody sees, as Excel does; "+stream": it takes the file as a stream, and reads it when its window
    /// gets message 0x8001, "+slowly": all of it as it loads, a little at a time; when the file is put away, "+leaves": it leaves its
    /// windows to us, "+late": it destroys them later, "+swaps": with the next file; "nowhere 1 400 +rejects": for 400 milliseconds from
    /// the first call on, and again from message 0x8003 on (or for as long as that says), it turns every call away as Office does when it
    /// is busy; "made": it stops right after its object was made, "destroy": as its window goes; "+asks": instead of stopping it asks a
    /// question, out of sight, which takes itself for answered in the end, "+loudly": one that wants the keyboard, "+small": one with a
    /// small title bar, "+early": in a window it has had all the time, "+ends": and the program ends with that; "+takes": it gives its
    /// window the keyboard when that gets message 0x8005; "+seizes": it gives its window the keyboard ten times a second once the file
    /// shows; "+afterwards": it puts its window into ours only a second after that; "+beside": another of its threads has a window called
    /// "beside" that ours owns, and stops at the place "beside"; "+holds": it has the file open until it puts it away; "+fails": there is no
    /// memory to make its object); its class. It
    /// writes the name of each file it is given, with "+tells" also "away" when it puts one away, and with "+counts" "free" when nobody has
    /// its object any more.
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
            using System.Runtime.InteropServices.ComTypes;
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
            [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            public interface IInitializeWithStream { void Initialize(IStream file, uint mode); }
            [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            public interface IClassFactory
            {
                void CreateInstance([MarshalAs(UnmanagedType.IUnknown)] object outer, ref Guid type, out IntPtr made);
                void LockServer(bool locked);
            }

            // Bound to the program's one thread, as Office's are.
            [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
            public class ByName : Previewer, IInitializeWithFile
            {
                public void Initialize(string path, uint mode)
                {
                    if (Program.Has("+holds")) _open = System.IO.File.OpenRead(path);
                    Console.WriteLine(path);
                    Program.At("init");
                }
            }

            [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
            public class ByStream : Previewer, IInitializeWithStream
            {
                IStream _file;
                public void Initialize(IStream file, uint mode)
                {
                    System.Runtime.InteropServices.ComTypes.STATSTG its;
                    file.Stat(out its, 0);
                    Console.WriteLine(its.pwcsName);
                    _file = file;
                    Program.Reads = delegate { Read(0); };
                    if (Program.Has("+slowly")) Read(10);
                    Program.At("init");
                }

                void Read(int pause)
                {
                    int all = 0;
                    IntPtr read = Marshal.AllocCoTaskMem(4);
                    var piece = new byte[1000];
                    _file.Seek(0, 0, IntPtr.Zero);
                    do
                    {
                        _file.Read(piece, piece.Length, read);
                        all += Marshal.ReadInt32(read);
                        Thread.Sleep(pause);
                    } while (Marshal.ReadInt32(read) > 0);
                    SetProp(_window, "Read", (IntPtr)all);
                }
            }

            public class Previewer : StandardOleMarshalObject, IPreviewHandler
            {
                [DllImport("user32.dll", CharSet = CharSet.Unicode)]
                static extern IntPtr CreateWindowEx(uint ex, string type, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
                [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr window, int x, int y, int w, int h, bool repaint);
                [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr window);
                [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int how);
                [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr window, bool enabled);
                [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint which);
                [DllImport("user32.dll", CharSet = CharSet.Unicode)] protected static extern bool SetProp(IntPtr window, string name, IntPtr value);
                [DllImport("user32.dll", EntryPoint = "SetFocus")] static extern IntPtr Focus(IntPtr window);
                [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, int message, IntPtr w, IntPtr l);
                [DllImport("user32.dll", CharSet = CharSet.Unicode)]
                static extern IntPtr DialogBoxIndirectParam(IntPtr instance, byte[] looks, IntPtr parent, Answers answers, IntPtr data);
                delegate IntPtr Answers(IntPtr question, int message, IntPtr w, IntPtr l);
                [DllImport("user32.dll")] static extern bool EndDialog(IntPtr question, IntPtr answer);
                [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr window, IntPtr id, int ms, IntPtr proc);
                protected IntPtr _window;
                protected IDisposable _open;
                IntPtr _frame, _question;
                int _told, _shows;
                readonly System.Collections.Generic.List<IntPtr> _more = new System.Collections.Generic.List<IntPtr>();

                public void SetWindow(IntPtr window, ref RECT r)
                {
                    _frame = window;
                    Program.Asks = Ask;
                    if (Program.Has("+afterwards")) return;
                    _window = CreateWindowEx(0, "EDIT", "", 0x50000000, 0, 0, r.Right, r.Bottom, window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    TakeFocus();
                    new Left().AssignHandle(_window);
                    if (Program.Has("+beside")) new Thread(delegate()
                    {
                        CreateWindowEx(0, "STATIC", "beside", 0x80000000, 0, 0, 10, 10, _window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        var beside = new System.Windows.Forms.Timer { Interval = 100 };
                        beside.Tick += delegate { Program.At("beside"); };
                        beside.Start();
                        Application.Run();
                    }) { IsBackground = true }.Start();
                    if (Program.Has("+three")) for (int i = 0; i < 2; i++)
                    {
                        _more.Add(CreateWindowEx(0, "EDIT", "", 0x50000000, 5, 5, 20, 20, window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
                        if (Program.Has("+focus")) Focus(_more[i]);
                    }
                    if (Program.Has("+owned") || Program.Has("+tip"))
                    {
                        _more.Add(CreateWindowEx(0x80, "STATIC", "tip", 0x80000000, -30000, -30000, 10, 10, _window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
                        if (Program.Has("+owned")) ShowWindow(_more[_more.Count - 1], 4); // without the keyboard
                    }
                    if (Program.Has("+early")) _question = CreateWindowEx(0x8000000, "STATIC", "question", 0x80000000, -30000, -30000, 10, 10, _window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    IntPtr elsewhere = Program.Has("+elsewhere") ? CreateWindowEx(0, "STATIC", "", 0x80000000, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) : IntPtr.Zero;
                    if (Program.Has("+inner")) new Thread(delegate()
                    {
                        if (elsewhere != IntPtr.Zero) CreateWindowEx(0, "EDIT", "", 0x50000000, 5, 5, 20, 20, elsewhere, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        CreateWindowEx(0, "EDIT", "", 0x50000000, 5, 5, 20, 20, _window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        var inner = new System.Windows.Forms.Timer { Interval = 100 };
                        inner.Tick += delegate { Program.At("inner"); while (Program.Has("+both") && Program.Hangs) Thread.Sleep(10); };
                        inner.Start();
                        Application.Run();
                    }) { IsBackground = true }.Start();
                    Program.At("window");
                    if (Program.Has("+mute")) for (int i = 0; i < 4; i++) new Thread(delegate()
                    {
                        CreateWindowEx(0, "EDIT", "", 0x50000000, 5, 5, 20, 20, _window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        Thread.Sleep(-1);
                    }) { IsBackground = true }.Start();
                }
                public void SetRect(ref RECT r)
                {
                    SetProp(_window, "Told", (IntPtr)(++_told));
                    MoveWindow(_window, 0, 0, r.Right, r.Bottom, true);
                    Program.At("rect");
                }
                public void DoPreview()
                {
                    if (Program.Before != null) { Program.Before(); Program.Before = null; }
                    TakeFocus();
                    Program.At("preview");
                    TakeFocus();
                    if (Program.Place == "shown") PostMessage(_window, 0x8002, IntPtr.Zero, IntPtr.Zero);
                    var later = new System.Windows.Forms.Timer { Interval = Program.Place == "left" ? 10 : 100 };
                    later.Tick += delegate
                    {
                        if (Program.At("later") && Program.Has("+replaces"))
                        {
                            IntPtr before = _window;
                            _window = CreateWindowEx(0, "EDIT", "", 0x50000000, 0, 0, 300, 200, _frame, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                            DestroyWindow(before);
                        }
                        if (Program.Leaving) Program.At("left");
                        if (Program.Has("+seizes")) Focus(_window);
                        if (++_shows == 12 && Program.Has("+afterwards")) _window = CreateWindowEx(0, "EDIT", "", 0x50000000, 0, 0, 300, 200, _frame, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    };
                    later.Start();
                }
                void Ask(int ms)
                {
                    if (_question != IntPtr.Zero)
                    {
                        EnableWindow(GetAncestor(_window, 2), false);
                        ShowWindow(_question, 4);
                        for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.ElapsedMilliseconds < ms; Thread.Sleep(10)) Application.DoEvents();
                        EnableWindow(GetAncestor(_window, 2), true);
                        ShowWindow(_question, 0);
                        return;
                    }
                    var looks = new byte[32]; // nothing in it
                    looks[3] = 0x80; // WS_POPUP
                    if (!Program.Has("+loudly")) looks[7] = 0x08; // WS_EX_NOACTIVATE
                    if (Program.Has("+small")) { looks[2] = 0xC0; looks[4] = 0x80; } // WS_CAPTION, WS_EX_TOOLWINDOW
                    DialogBoxIndirectParam(IntPtr.Zero, looks, _window, delegate(IntPtr question, int message, IntPtr w, IntPtr l)
                    {
                        if (message == 0x110) { MoveWindow(question, -30000, -30000, 10, 10, false); SetTimer(question, (IntPtr)1, ms, IntPtr.Zero); }
                        if (message == 0x113 && Program.Has("+ends")) System.Diagnostics.Process.GetCurrentProcess().Kill();
                        if (message == 0x113) EndDialog(question, IntPtr.Zero);
                        return IntPtr.Zero;
                    }, IntPtr.Zero);
                }
                void TakeFocus()
                {
                    if (Program.Has("+focus")) Focus(_window);
                    if (!Program.Has("+hidden")) return;
                    if (_hidden == IntPtr.Zero) _hidden = CreateWindowEx(0, "STATIC", "", 0x80000000, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    Focus(_hidden);
                }
                static IntPtr _hidden;
                public void Unload()
                {
                    if (Program.Has("+tells")) Console.WriteLine("away");
                    Program.At("unload");
                    if (_open != null) _open.Dispose();
                    if (Program.Has("+leaves")) return;
                    if (Program.Has("+swaps")) { Program.Before = Destroy; return; }
                    if (!Program.Has("+late")) { Destroy(); return; }
                    var late = new System.Windows.Forms.Timer { Interval = 700 };
                    late.Tick += delegate { late.Stop(); Destroy(); };
                    late.Start();
                }
                void Destroy()
                {
                    foreach (IntPtr more in _more) DestroyWindow(more);
                    if (!Program.Has("+mute")) DestroyWindow(_window); // it would wait for them
                }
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
                    if (Program.Has("+fails")) throw new OutOfMemoryException();
                    IntPtr unknown = Marshal.GetIUnknownForObject(Program.Has("+stream") ? (object)new ByStream() : new ByName());
                    try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref type, out made)); }
                    finally { if (Program.Has("+counts")) Count(unknown); else Marshal.Release(unknown); }
                    if (Program.Place == "made") PostThreadMessage(GetCurrentThreadId(), 0x8004, IntPtr.Zero, IntPtr.Zero);
                }
                public void LockServer(bool locked) { }
                [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, int message, IntPtr w, IntPtr l);
                [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

                static void Count(IntPtr its)
                {
                    var counts = new System.Windows.Forms.Timer { Interval = 50 };
                    counts.Tick += delegate
                    {
                        Marshal.AddRef(its);
                        if (Marshal.Release(its) > 1) return;
                        counts.Stop();
                        Console.WriteLine("free");
                    };
                    counts.Start();
                }
            }

            class Told : IMessageFilter
            {
                [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr window);
                public bool PreFilterMessage(ref Message m)
                {
                    if (m.Msg == 0x8000) Program.At("told");
                    if (m.Msg == 0x8001) Program.Reads();
                    if (m.Msg == 0x8002) Program.At("shown");
                    if (m.Msg == 0x8003) Rejects.Until = 0;
                    if (m.Msg == 0x8003 && m.WParam != IntPtr.Zero) Program.Ms = (int)m.WParam;
                    if (m.Msg == 0x8004) Program.At("made");
                    if (m.Msg == 0x8005) SetFocus(m.HWnd);
                    return m.Msg >= 0x8000 && m.Msg <= 0x8005;
                }
            }

            [ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            public interface ICallFilter
            {
                [PreserveSig] int HandleInComingCall(int type, IntPtr caller, int ticks, IntPtr info);
                [PreserveSig] int RetryRejectedCall(IntPtr called, int ticks, int why);
                [PreserveSig] int MessagePending(IntPtr called, int ticks, int type);
            }

            [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
            public class Rejects : ICallFilter
            {
                public static long Until;
                public int HandleInComingCall(int type, IntPtr caller, int ticks, IntPtr info)
                {
                    long now = System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
                    if (Until == 0) Until = now + Program.Ms;
                    return now < Until ? 2 : 0; // "try again later"
                }
                public int RetryRejectedCall(IntPtr called, int ticks, int why) { return -1; }
                public int MessagePending(IntPtr called, int ticks, int type) { return 2; }
            }

            // "left": stops in the very moment its window has lost the focus.
            class Left : NativeWindow
            {
                [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetProp(IntPtr window, string name, IntPtr value);
                int _lost;

                protected override void WndProc(ref Message m)
                {
                    if (m.Msg == 8) { SetProp(m.HWnd, "Lost", (IntPtr)(++_lost)); Program.At("loses"); } // WM_KILLFOCUS
                    if (m.Msg == 2) Program.At("destroy");
                    if (m.Msg == 0x21) Program.At("click"); // WM_MOUSEACTIVATE
                    if (m.Msg == 0x20A) Program.At("wheel"); // WM_MOUSEWHEEL
                    if (m.Msg == 0x21 && Program.Has("+shy")) { m.Result = (IntPtr)3; return; } // MA_NOACTIVATE
                    base.WndProc(ref m);
                    if (m.Msg == 0x201) Program.At("pressed"); // WM_LBUTTONDOWN: the mouse is its window's until that hears of the release
                    if (m.Msg != 8 || Program.Place != "left") return;
                    Program.Leaving = true;
                    Thread.Sleep(20); // a timer's message is due by then, and there is more for the mouse
                }
            }

            static class Program
            {
                public static bool Leaving;
                public static Action Before, Reads;
                public static Action<int> Asks;
                public static volatile bool Hangs;
                [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
                [DllImport("ole32.dll")] static extern int CoRegisterMessageFilter(ICallFilter filter, out ICallFilter before);
                [DllImport("ole32.dll")]
                static extern int CoRegisterClassObject(ref Guid type, [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);
                public static string Place { get { return _place; } }
                static string _place, _options = "";
                static int _times, _ms;
                public static int Ms { get { return _ms; } set { _ms = value; } }
                public static bool Has(string option) { return _options.Contains(option); }
                static bool _waits;

                public static bool At(string place)
                {
                    if (place != _place || (Has("+again") ? --_times > 0 : --_times != 0)) return false;
                    Hangs = true;
                    if (Has("+asks")) Asks(_ms);
                    else if (_waits) new ManualResetEventSlim().Wait(_ms); // answers calls and sent messages meanwhile, as .NET does there
                    else Thread.Sleep(_ms);
                    Hangs = false;
                    return true;
                }

                [STAThread]
                static int Main(string[] args)
                {
                    SetProcessDPIAware(); // as the tests are
                    if (args[0] == "window") // another program's window, for the tests with a real mouse; "window told 1 2000": as with a previewer
                    {
                        Application.AddMessageFilter(new Told());
                        if (args.Length > 1) { _place = args[1]; _times = int.Parse(args[2]); _ms = int.Parse(args[3]); }
                        Application.Run(new Form { TopMost = true, StartPosition = FormStartPosition.Manual, Bounds = new System.Drawing.Rectangle(150, 560, 300, 120), Text = "other" });
                        return 0;
                    }
                    foreach (string a in args) if (a[0] == '+') _options += a;
                    args = Array.FindAll(args, a => a[0] != '+');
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
                    ICallFilter none;
                    if (Has("+rejects")) CoRegisterMessageFilter(new Rejects(), out none);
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
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint to, bool attached);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint how);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetPropW(IntPtr window, string name);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo { public int Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret; public RECT CaretRect; }
}
