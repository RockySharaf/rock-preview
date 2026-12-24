using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Anything.Core;
using Anything.Preview;
using Anything.Preview.Interop;
using Xunit;
using static Anything.Tests.Content.Preview.PreviewFixtures;

namespace Anything.Tests.Content.Preview;

/// <summary>
/// The window goes on while another program loads a file for a preview. (Before, it took no click and no key until that was
/// done, for up to a minute.)
/// </summary>
public sealed partial class PreviewHandlerHostTests
{
    const string File1 = @"C:\some\file.doc", File2 = @"C:\some\other.doc";

    [Theory]
    [InlineData("create")]
    [InlineData("init")]
    [InlineData("window")]
    [InlineData("rect")]
    [InlineData("preview")]
    public void The_window_goes_on_while_a_previewer_loads_even_if_that_never_ends(string place)
    {
        Guid slow = Start(place + " 1 2000"), stuck = Start(place);
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            int width = 300;
            foreach (bool ends in new[] { true, false })
            {
                SetFocus(form.Box.Handle);
                IntPtr window = 0;
                var seen = new Stopwatch();
                bool shows = Goes(() => host.Loads(File1, ends ? slow : stuck, patienceMs: ends ? 20_000 : 2000), () =>
                {
                    // What Windows and a person do to a window: keyboard cues off and on, another keyboard, another place and size.
                    SendMessageW(form.Handle, 0x127, 0x30001, 0);
                    SendMessageW(form.Handle, 0x127, 0x30002, 0);
                    SendMessageW(host.Handle, 0x51, 0, GetKeyboardLayout(0));
                    host.Width = ++width;
                    form.Left = -30_000 - width;
                    Assert.Equal(form.Box.Handle, GetFocus());
                    if (window == 0) { window = Window(host); seen.Restart(); }
                    else if (seen.ElapsedMilliseconds > 300) Assert.Equal(0, Ties(ThreadOf(window), ThreadOf(host.Handle)));
                });
                Assert.Equal((ends, ends ? null : PreviewHandlerRules.NoAnswer(2000)), (shows, host.Error));
                if (!ends) continue;
                Assert.Equal(place is "window" or "rect" or "preview", seen.ElapsedMilliseconds > 1000);
                Pump(() => Inside(host) == new Size(width, 200), 10_000);
                Assert.Equal(new Size(width, 200), Inside(host));
                Pump(() => SharesInput(host, Window(host)), 10_000);
                Assert.Equal(1, Ties(ThreadOf(Window(host)), ThreadOf(host.Handle)));
            }
            Assert.Null(Inside(host));
        });
    }

    [Fact]
    public void Going_through_files_shows_the_last_one_and_gives_the_previewer_none_of_those_in_between()
    {
        Guid previewer = Start("init 1 1500");
        var program = _programs[^1];
        OnWindowThread(() =>
        {
            using var host = New();
            var first = program.StandardOutput.ReadLineAsync();
            var loads = new List<Task<bool>> { host.Loads(@"C:\some\1.doc", previewer) };
            Pump(() => first.IsCompleted, 10_000);
            Assert.Equal(@"C:\some\1.doc", first.Result);
            for (int i = 2; i <= 6; i++)
            {
                Within(1200, () => { loads.Add(host.Loads($@"C:\some\{i}.doc", previewer)); return true; });
                Pump(() => false, 50);
            }
            Assert.All(loads.SkipLast(1), load => Assert.True(load is { IsCompleted: true, Result: false }));
            Assert.True(Goes(() => loads[^1]), host.Error);
            Assert.Equal((@"C:\some\6.doc", new Size(300, 200)), (host.LoadedPath, Inside(host)));
            Pump(() => PreviewFrames.Mine().Count == 1, 10_000);
            Assert.Single(PreviewFrames.Mine());
        });
        program.Kill();
        Assert.Equal(@"C:\some\6.doc", program.StandardOutput.ReadToEnd().Trim());
    }

    [Theory]
    [InlineData("create", false)]
    [InlineData("init", false)]
    [InlineData("window", false)]
    [InlineData("rect", false)]
    [InlineData("preview", false)]
    [InlineData("init", true)]
    [InlineData("preview", true)]
    public void A_file_can_be_left_and_the_window_be_closed_while_a_previewer_loads(string place, bool closed)
    {
        Guid slow = Start(place + " 1 2500");
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            Task<bool> load = Task.FromResult(true);
            Within(1800, () => { load = host.Loads(File1, slow); return true; });
            bool comes = place is "window" or "rect" or "preview";
            Pump(() => comes && Window(host) != 0, comes ? 10_000 : 800);
            IntPtr window = Window(host);
            Assert.Equal(comes, window != 0);
            uint its = ThreadOf(window), ours = ThreadOf(host.Handle);

            Within(1500, () => { if (closed) form.Close(); else host.Unload(); return true; });
            Assert.True(load is { IsCompleted: true, Result: false });
            if (!closed) Assert.Null(Inside(host));
            Assert.Equal(window != 0, IsWindow(window)); // it knows nothing yet
            Pump(() => PreviewFrames.Mine().Count == 0, 6000);
            Assert.Empty(PreviewFrames.Mine());
            Assert.False(IsWindow(window));
            if (its != 0) Assert.Equal(0, Ties(its, ours));
        });
    }

    [Fact]
    public void One_that_never_finishes_a_file_holds_up_only_the_next_of_its_own()
    {
        Guid stuck = Start("init");
        var said = _programs[^1].StandardOutput.ReadLineAsync();
        Guid good = Start("nowhere");
        OnWindowThread(() =>
        {
            using var host = New();
            Within(2000, () => { host.Loads(File1, stuck); return true; });
            Pump(() => said.IsCompleted, 10_000); // it has the file
            Assert.True(Within(8000, () => Goes(() => host.Loads(File2, good))), host.Error);
            Assert.False(Goes(() => host.Loads(File2, stuck, patienceMs: 1000)));
            Assert.Equal((true, false, PreviewHandlerRules.BusyAdvice(null)), (host.Busy, host.Started, host.Error));
            Assert.True(Goes(() => host.Loads(File2, good)), host.Error);
        });
    }

    [Fact]
    public void Two_panes_load_side_by_side()
    {
        Guid one = Start("preview 1 1500"), other = Start("preview 1 1500");
        OnWindowThread(() =>
        {
            using PreviewHandlerHost left = New(), right = New();
            bool both = false;
            var first = left.Loads(File1, one);
            Assert.True(Goes(() => right.Loads(File1, other),
                () => both |= !first.IsCompleted && Window(left) != 0 && Window(right) != 0), right.Error);
            Assert.True(both);
            Assert.True(Goes(() => first), left.Error);
            Assert.Equal((new Size(300, 200), new Size(300, 200)), (Inside(left), Inside(right)));
        });
    }

    [Fact]
    public void Two_panes_give_one_program_a_file_after_the_other_and_neither_is_blamed_for_the_wait()
    {
        Guid slow = Start("init 1 3000 +again");
        OnWindowThread(() =>
        {
            using PreviewHandlerHost one = New(), other = New();
            var first = one.Loads(File1, slow, patienceMs: 5500);
            Assert.True(Goes(() => other.Loads(File2, slow, patienceMs: 5500)), other.Error);
            Assert.True(Goes(() => first), one.Error);
            Assert.Equal((File1, File2), (one.LoadedPath, other.LoadedPath));
            Pump(() => Window(one) != 0, 10_000); // it may have been out of the window while the other one loaded
            Assert.Equal((new Size(300, 200), new Size(300, 200)), (Inside(one), Inside(other)));
            uint its = ThreadOf(Window(one)), ours = ThreadOf(one.Handle);
            Pump(() => Ties(its, ours) == 2, 10_000);
            Assert.Equal(2, Ties(its, ours));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // it goes away meanwhile
    public void A_pane_waits_in_peace_while_its_program_loads_a_file_for_another(bool leaves)
    {
        Guid program = Start("init 2 3500");
        OnWindowThread(() =>
        {
            using var form = new Away(giveUp: 1000);
            var one = form.Host;
            using var other = New();
            one.Stopped += (_, _) => Assert.Fail("given up on");
            Assert.True(one.Load(File1, program, outOfProcess: true, 20_000), one.Error);
            IntPtr window = Window(one);
            var clock = Stopwatch.StartNew();
            Assert.True(Goes(() => other.Loads(File2, program), () =>
            {
                SendMessageW(form.Handle, 0x127, 0x30001, 0);
                SendMessageW(form.Handle, 0x127, 0x30002, 0);
                if (clock.ElapsedMilliseconds < 500) return;
                if (leaves) one.Unload();
                else one.Width = 400;
            }), other.Error);
            Assert.Equal(new Size(300, 200), Inside(other));
            if (leaves)
            {
                Pump(() => PreviewFrames.Mine().Count == 1, 3000); // those of the one that has gone are cleared away with the next file
                Pump(() => !IsWindow(window), 3000);
                Assert.False(IsWindow(window));
            }
            else
            {
                Pump(() => Inside(one) == new Size(400, 200), 4000);
                Assert.Equal(new Size(400, 200), Inside(one));
                Assert.NotNull(one.LoadedPath);
            }
        });
    }

    [Theory]
    [InlineData("+focus +three", false)]
    [InlineData("+focus +three", true)] // and the mouse is over it
    [InlineData("+hidden", false)]
    [InlineData("+hidden", true)]
    [InlineData("+seizes", false)]
    public void One_that_takes_the_keyboard_gets_it_only_with_a_click(string takes, bool comes)
    {
        Guid previewer = Start("preview 1 1000 " + takes);
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            SetFocus(form.Box.Handle);
            int lost = 0;
            form.Box.LostFocus += (_, _) => lost++; // for a box with a new name in it, that is the end
            Assert.True(Goes(() => comes ? host.Loads(File1, previewer) : host.LoadAsync(File1, previewer, outOfProcess: true)), host.Error);
            uint its = ThreadOf(Window(host)), ours = ThreadOf(host.Handle);
            Pump(() => false, 1500);
            Assert.Equal((form.Box.Handle, 0), (GetFocus(), lost));
            if (!comes) Assert.Equal(0, Ties(its, ours));

            _ = Task.Run(() => SendMessageW(host.Handle, 0x210, 0x201, 0)); // so Windows tells of a click in the previewer's window
            int windows = takes.Contains("+three") ? 3 : 1;
            Pump(() => Ties(its, ours) == windows, 2000);
            Assert.Equal(windows, Ties(its, ours)); // (whether it has the keyboard then depends on where the mouse is)
        });
    }

    [Fact]
    public void Its_program_is_tied_to_the_window_only_when_the_user_comes_to_the_preview()
    {
        Guid previewer = Start("nowhere");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(Goes(() => host.LoadAsync(File1, previewer, outOfProcess: true)), host.Error);
            uint its = ThreadOf(Window(host)), ours = ThreadOf(host.Handle);
            Pump(() => Ties(its, ours) > 0, 1000);
            Assert.Equal(0, Ties(its, ours));
            host.Touch();
            Pump(() => Ties(its, ours) > 0, 1000);
            Assert.Equal(1, Ties(its, ours));
        });
    }

    [Theory]
    [InlineData("preview 1 1000 +asks")]
    [InlineData("later 2 1000 +asks")] // right after the file shows
    [InlineData("later 15 1000 +asks")] // when its program is tied to the window
    [InlineData("preview 1 1000 +asks +small")]
    [InlineData("later 15 1000 +asks +small")]
    [InlineData("preview 1 1000 +asks +ends")] // it never comes to an answer
    [InlineData("later 15 1000 +asks +ends")]
    public void A_question_that_a_previewer_asks_leaves_the_window_usable(string place)
    {
        Guid asking = Start(place);
        OnWindowThread(() =>
        {
            using var form = new Away();
            bool asked = false;
            void Look() => asked |= !IsWindowEnabled(form.Handle); // Windows lets nobody into it until the question is answered
            Assert.True(Goes(() => form.Host.Loads(File1, asking), Look) || place == "preview 1 1000 +asks +ends", form.Host.Error);
            Pump(() => { Look(); return asked; }, 4000);
            Assert.True(asked);
            Pump(() => IsWindowEnabled(form.Handle), place.EndsWith("+ends") ? 6000 : 1500);
            Assert.True(IsWindowEnabled(form.Handle));
        });
    }

    [Fact]
    public void A_question_whose_program_ends_when_the_file_was_long_given_up_leaves_the_window_usable()
    {
        Guid asking = Start("preview 1 4000 +asks +ends");
        OnWindowThread(() =>
        {
            using var form = new Away();
            Assert.False(Goes(() => form.Host.Loads(File1, asking, patienceMs: 1000)));
            Pump(() => false, 1500);
            Assert.False(IsWindowEnabled(form.Handle)); // it can still be answered
            Pump(() => IsWindowEnabled(form.Handle), 8000);
            Assert.True(IsWindowEnabled(form.Handle));
        });
    }

    /// <summary>Also when ours has come to the front since the last time, as it does with every click into it.</summary>
    [Theory]
    [InlineData("tip")]
    [InlineData("beside")] // another thread's
    public void A_tooltip_of_the_previewers_shows_in_front_of_our_window(string name)
    {
        Guid previewer = Start("nowhere +" + name);
        uint program = (uint)_programs[^1].Id;
        OnWindowThread(() =>
        {
            using var form = new Away();
            Assert.True(form.Host.Load(File1, previewer, outOfProcess: true), form.Host.Error);
            Pump(() => WindowOf(program, name) != 0, 3000);
            IntPtr tip = WindowOf(program, name);
            for (int i = 0; i < 3; i++)
            {
                Pump(() => false, 1200);
                SetWindowPos(form.Handle, 0, 0, 0, 0, 0, 0x13); // to the front, without the keyboard
                ShowWindowAsync(tip, 4); // without the keyboard
                Pump(() => IsWindowVisible(tip), 3000);
                Pump(InFront, 1000);
                Assert.True(InFront(), "round " + i);
                Assert.Equal(0, GetWindowLongW(tip, -20) & 8); // but not in front of every other program's
                ShowWindowAsync(tip, 0);
                Pump(() => !IsWindowVisible(tip), 3000);
            }

            bool InFront()
            {
                IntPtr window = form.Handle;
                while (window != 0 && window != tip) window = GetWindow(window, 3); // the one before
                return window != 0;
            }
        });
    }

    /// <summary>A dialog of Windows', to choose a file say, locks our window first and may take some seconds to show then.</summary>
    [Theory]
    [InlineData("#32770", true)]
    [InlineData("STATIC", false)] // nothing that anybody could answer
    public void A_question_of_our_own_that_is_on_its_way_keeps_the_window_locked(string type, bool locks)
    {
        Guid previewer = Start("nowhere");
        OnWindowThread(() =>
        {
            using var form = new Away();
            Assert.True(form.Host.Load(File1, previewer, outOfProcess: true), form.Host.Error);
            IntPtr dialog = CreateWindowExW(0, type, "", 0x80000000, -30_000, -30_000, 10, 10, 0, 0, 0, 0);
            Assert.NotEqual(0, dialog);
            EnableWindow(form.Handle, false);
            Pump(() => IsWindowEnabled(form.Handle), 4000);
            Assert.Equal(locks, !IsWindowEnabled(form.Handle));
            DestroyWindow(dialog); // with nothing said to our window
            Pump(() => IsWindowEnabled(form.Handle), 4000);
            Assert.True(IsWindowEnabled(form.Handle));
        });
    }

    [Theory]
    [InlineData("preview 1 3500 +asks +early")]
    [InlineData("later 15 3500 +asks +early")]
    public void A_question_in_a_window_that_was_there_before_locks_ours_until_it_is_answered_and_stays_in_front(string place)
    {
        Guid asking = Start(place);
        OnWindowThread(() =>
        {
            using var form = new Away();
            var locked = new Stopwatch();
            bool ours = false;
            void Look()
            {
                if (IsWindowEnabled(form.Handle)) { locked.Stop(); return; }
                locked.Start();
                ours |= WindowOf((uint)_programs[^1].Id, "question") is var question && IsWindowVisible(question) && GetWindow(question, 4) == form.Handle;
            }
            Assert.True(Goes(() => form.Host.Loads(File1, asking), Look), form.Host.Error);
            Pump(() => { Look(); return locked.ElapsedMilliseconds > 0 && !locked.IsRunning; }, 8000);
            Assert.InRange(locked.ElapsedMilliseconds, 3000, 6000);
            Assert.True(ours);
        });
    }

    [Fact]
    public void A_tooltip_of_another_of_its_threads_ties_that_one_to_the_window_no_more_than_the_previewer()
    {
        Guid previewer = Start("preview 1 1500 +beside");
        uint program = (uint)_programs[^1].Id;
        OnWindowThread(() =>
        {
            using var form = new Away();
            IntPtr beside = 0;
            var seen = new Stopwatch();
            (IntPtr, int) Tied() => (GetWindow(beside, 4), Ties(ThreadOf(beside), ThreadOf(form.Handle))); // its owner
            Assert.True(Goes(() => form.Host.Loads(File1, previewer), () =>
            {
                if (beside == 0) { beside = Find(); seen.Restart(); }
                else if (seen.ElapsedMilliseconds > 300) Assert.Equal((0, 0), Tied());
            }), form.Host.Error);
            Assert.NotEqual(0, beside);
            Pump(() => Ties(ThreadOf(Window(form.Host)), ThreadOf(form.Handle)) == 1, 3000); // the user has come to the preview
            Pump(() => Tied() != (0, 0), 1500);
            Assert.Equal((0, 0), Tied());
        });

        IntPtr Find() => WindowOf(program, "beside");
    }

    /// <summary>A program's window with that name that is in no other one.</summary>
    static IntPtr WindowOf(uint program, string name)
    {
        for (IntPtr window = 0; (window = FindWindowExW(0, window, null, name)) != 0;)
            if (GetWindowThreadProcessId(window, out uint its) != 0 && its == program) return window;
        return 0;
    }

    [Theory]
    [InlineData("tip", false)]
    [InlineData("tip", true)] // the user has come to the preview
    [InlineData("beside", false)]
    [InlineData("beside", true)]
    public void A_window_of_the_previewers_is_owned_by_ours_only_while_it_can_be_seen(string name, bool comes)
    {
        Guid previewer = Start("nowhere +" + name);
        uint program = (uint)_programs[^1].Id;
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            Assert.True(Goes(() => comes ? host.Loads(File1, previewer) : host.LoadAsync(File1, previewer, outOfProcess: true)), host.Error);
            uint its = ThreadOf(Window(host)), ours = ThreadOf(form.Handle);
            Pump(() => WindowOf(program, name) != 0 && Ties(its, ours) == (comes ? 1 : 0), 3000);
            IntPtr window = WindowOf(program, name);
            foreach (bool seen in new[] { false, true, false })
            {
                ShowWindowAsync(window, seen ? 4 : 0); // without the keyboard
                (IntPtr, int) expected = (seen ? form.Handle : 0, (comes ? 1 : 0) + (seen && comes && name == "tip" ? 1 : 0));
                Pump(() => Now() == expected, 3000);
                Assert.Equal(expected, Now());
                Pump(() => Now() != expected, 1200);
                Assert.Equal(expected, Now());
            }
            if (name == "beside") Assert.Equal(0, Ties(ThreadOf(window), ours));

            (IntPtr, int) Now() => (GetWindow(window, 4), Ties(its, ours));
        });
    }

    [Theory]
    [InlineData("later 15 3000 +tip")]
    [InlineData("beside 15 3000 +beside")] // another of its threads
    public void One_that_stops_after_the_user_has_come_to_the_preview_holds_up_no_menu(string place)
    {
        Guid slow = Start(place);
        uint program = (uint)_programs[^1].Id;
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            Assert.True(host.Load(File1, slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => Ties(ThreadOf(window), ThreadOf(host.Handle)) == 1, 1400);
            SetFocus(form.Box.Handle);
            if (place.StartsWith("beside")) window = WindowOf(program, "beside");
            for (var clock = Stopwatch.StartNew(); InputTie.Answers(window, 50) && clock.ElapsedMilliseconds < 5000;) Application.DoEvents();
            Assert.False(InputTie.Answers(window, 50));
            using var menu = new ContextMenuStrip();
            menu.Items.Add("one");
            Within(1200, () =>
            {
                menu.Show(form, -100, -100);
                menu.Close();
                form.Hide();
                form.Show();
                return true;
            });
            Assert.False(InputTie.Answers(window, 50)); // so that would have waited for it
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_that_loads_a_file_for_another_pane_doesnt_get_the_keyboard_through_the_one_where_the_user_was(bool window)
    {
        Guid program = Start("nowhere +takes");
        OnWindowThread(() =>
        {
            using var form = new Away();
            using var second = new Away();
            PreviewHandlerHost one = form.Host, other = window ? second.Host : New(settle: 500);
            if (!window) (other.Left, other.Parent) = (320, form);
            Assert.True(one.Load(File1, program, outOfProcess: true, 20_000), one.Error); // the user comes to this one
            uint its = ThreadOf(Window(one)), ours = ThreadOf(one.Handle);
            Pump(() => Ties(its, ours) == 1, 3000);
            Assert.Equal(1, Ties(its, ours));
            SetFocus(form.Box.Handle);
            Assert.True(Goes(() => other.LoadAsync(File2, program, outOfProcess: true)), other.Error);
            Pump(() => Ties(its, ours) != 0, 2500);
            PostMessageW(Window(other), 0x8005, 0, 0);
            Pump(() => GetFocus() != form.Box.Handle, 500);
            Assert.Equal((form.Box.Handle, 0), (GetFocus(), Ties(its, ours)));
            one.Touch();
            Pump(() => Ties(its, ours) == 2, 3000);
            Assert.Equal(2, Ties(its, ours));
        });
    }

    [Fact]
    public void Nothing_is_kept_of_a_third_program_that_hung_inside_the_previewer_as_its_file_was_left()
    {
        Guid previewer = Start("inner 5 2000 +inner");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(File1, previewer, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => GetWindow(window, 5) != 0, 3000);
            uint inner = ThreadOf(GetWindow(window, 5));
            Pump(() => Kept(inner), 6000);
            Assert.True(Kept(inner));
            host.Unload();
            Pump(() => PreviewFrames.Mine().Count == 0 && !Kept(inner), 10_000);
            Assert.Equal((0, false), (PreviewFrames.Mine().Count, Kept(inner)));
        });

        static bool Kept(uint thread) { lock (InputTie.Untied) return InputTie.Untied.Keys.Any(tie => tie.Thread == thread); }
    }

    [Theory]
    [InlineData("shown")]   // its program has another pane's to load
    [InlineData("loading")] // it is still on its way into the previewer
    [InlineData("again")]   // and the user went to another file and came back meanwhile
    [InlineData("before")]  // or has gone on to another file
    public void A_file_is_soon_free_when_that_is_waited_for_though_the_program_is_busy(string its)
    {
        bool shows = its == "shown";
        Guid program = Start(shows ? "init 2 1500 +holds" : "init 1 1500 +holds");
        var said = _programs[^1].StandardOutput;
        string first = _dir.File("first.file", [1]), second = _dir.File("second.file", [2]);
        OnWindowThread(() =>
        {
            using PreviewHandlerHost one = New(patience: 6000), other = New();
            if (shows)
            {
                Assert.True(one.Load(first, program, outOfProcess: true, 20_000), one.Error);
                Assert.Equal(first, said.ReadLine());
                other.Loads(second, program);
            }
            else one.Loads(first, program);
            var given = said.ReadLineAsync();
            Pump(() => given.IsCompleted, 10_000);
            Assert.Equal(shows ? second : first, given.Result);
            if (its is "again" or "before") one.Loads(second, program);
            if (its == "again") one.Loads(first, program);
            if (its != "before") one.Unload();
            OutsideHandler.WaitUntilFree(file => file == first);
            File.Delete(first); // to give it another name, say
        });
    }

    [Fact]
    public void An_object_that_was_made_is_let_go_of_even_if_its_program_stops_right_after_that()
    {
        Guid previewer = Start("made 1 3000 +counts");
        var said = _programs[^1].StandardOutput.ReadLineAsync();
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.False(Goes(() => host.Loads(File1, previewer, patienceMs: 1000)));
            Pump(() => said.IsCompleted, 15_000);
            Assert.True(said.IsCompleted, "somebody has it still");
            Assert.Equal("free", said.Result);
        });
    }

    [Fact]
    public void A_slow_end_of_a_previewers_window_holds_up_nobody()
    {
        Guid slow = Start("destroy 1 2500 +leaves");
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(File1, slow, outOfProcess: true, 20_000), host.Error);
            Within(1200, () => { host.Unload(); return true; });
            Goes(() => Task.Delay(3000).ContinueWith(_ => true));
            Pump(() => PreviewFrames.Mine().Count == 0, 5000);
            Assert.Empty(PreviewFrames.Mine());
        });
    }

    [Fact]
    public void The_keyboard_can_leave_a_previewer_at_once_while_its_program_loads_a_file_for_another_pane()
    {
        Guid program = Start("init 2 3000");
        var said = _programs[^1].StandardOutput;
        OnWindowThread(() =>
        {
            using var form = new Away();
            using var other = New();
            var one = form.Host;
            Assert.True(one.Load(File1, program, outOfProcess: true, 20_000), one.Error);
            Assert.Equal(File1, said.ReadLine());
            IntPtr window = Window(one);
            uint its = ThreadOf(window), ours = ThreadOf(one.Handle);
            Pump(() => Ties(its, ours) == 1, 3000);
            SetFocus(window); // the user has clicked into it
            Assert.Equal(window, GetFocus());
            var given = said.ReadLineAsync();
            var loads = other.Loads(File2, program);
            Pump(() => given.IsCompleted, 10_000);
            Within(1200, () => { SetFocus(form.Box.Handle); return true; });
            Assert.Equal((form.Box.Handle, 0), (GetFocus(), Ties(its, ours)));
            Assert.True(Goes(() => loads), other.Error);
        });
    }

    [Fact]
    public void One_that_puts_its_window_into_ours_only_after_the_file_shows_can_have_the_keyboard()
    {
        Guid late = Start("nowhere +afterwards");
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            Assert.True(host.Load(File1, late, outOfProcess: true, 20_000), host.Error);
            Assert.Equal(0, Window(host));
            Pump(() => Window(host) != 0, 5000);
            IntPtr window = Window(host);
            uint its = ThreadOf(window), ours = ThreadOf(host.Handle);
            Pump(() => Ties(its, ours) == 1, 3000);
            Assert.Equal(1, Ties(its, ours));
            SetFocus(window);
            Assert.Equal(window, GetFocus());
        });
    }

    [Fact]
    public void A_click_that_the_previewer_takes_only_after_a_later_one_elsewhere_leaves_the_keyboard_there()
    {
        Guid previewer = Start("preview 1 300 +hidden");
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            Assert.True(host.Load(File1, previewer, outOfProcess: true, 20_000), host.Error);
            uint its = ThreadOf(Window(host)), ours = ThreadOf(host.Handle);
            SetFocus(form.Box.Handle);
            PostMessageW(form.Box.Handle, 0x201, 1, 0);
            PostMessageW(form.Box.Handle, 0x202, 0, 0);
            Pump(() => false, 50);
            _ = Task.Run(() => SendMessageW(host.Handle, 0x210, 0x201, 0)); // as Windows tells of a click in the previewer's window
            bool wants = true; // until some program comes to the front, which takes the keyboard from every other
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 1500; Thread.Sleep(5))
            {
                wants &= FocusOf(its) != 0;
                Application.DoEvents();
                Assert.Equal(form.Box.Handle, GetFocus());
            }
            if (wants) Assert.Equal(0, Ties(its, ours));
        });
    }

    [Fact]
    public void A_dialog_of_ours_has_the_keyboard_back_at_once_when_a_previewer_that_loads_takes_it()
    {
        Guid slow = Start("preview 1 1500");
        OnWindowThread(() =>
        {
            using var form = new Away();
            using var dialog = new Away { Owner = form };
            EnableWindow(form.Handle, false); // as for any dialog
            SetFocus(dialog.Box.Handle);
            bool taken = false;
            Assert.True(Goes(() => form.Host.Loads(File1, slow), () =>
            {
                if (taken || Window(form.Host) == 0) return;
                taken = true;
                Pump(() => false, 50);
                SetFocus(0);
                Pump(() => GetFocus() != 0, 500);
                Assert.Equal(dialog.Box.Handle, GetFocus());
            }), form.Host.Error);
            Assert.True(taken);
            EnableWindow(form.Handle, true);
        });
    }

    [Fact]
    public void The_keyboard_stays_where_the_user_put_it_when_one_that_hung_answers_again()
    {
        Guid slow = Start("later 10 2500 +focus");
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            Assert.True(host.Load(File1, slow, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            uint its = ThreadOf(window), ours = ThreadOf(host.Handle);
            _ = Task.Run(() => SendMessageW(host.Handle, 0x210, 0x201, 0));
            Pump(() => Ties(its, ours) > 0, 900);
            SetFocus(window);
            Pump(() => Ties(its, ours) == 0, 5000);
            Assert.Equal(0, Ties(its, ours));
            SetFocus(form.Box.Handle);
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 5000; Thread.Sleep(5))
            {
                Application.DoEvents();
                Assert.Equal(form.Box.Handle, GetFocus());
            }
        });
    }

    [Fact]
    public void One_that_goes_on_working_once_the_file_shows_holds_up_nobody()
    {
        Guid busy = Start("shown 1 2500");
        OnWindowThread(() =>
        {
            using var form = new Away();
            var host = form.Host;
            Assert.True(Goes(() => host.Loads(File1, busy)), host.Error);
            IntPtr window = Window(host);
            uint its = ThreadOf(window), ours = ThreadOf(host.Handle);
            Assert.False(InputTie.Answers(window, 50));
            Assert.Equal(0, Ties(its, ours));
            var clock = Stopwatch.StartNew();
            Goes(() => Task.Delay(1500).ContinueWith(_ => true), () =>
            {
                Assert.Equal(0, Ties(its, ours));
                if (clock.ElapsedMilliseconds < 200) return;
                host.Width = 400;
                SendMessageW(form.Handle, 0x127, 0x30001, 0); // whether keyboard cues show
                SendMessageW(form.Handle, 0x127, 0x30002, 0);
                SendMessageW(form.Handle, 0x51, 0, GetKeyboardLayout(0)); // another input language
            });
            Pump(() => Ties(its, ours) == 1 && Inside(host) == new Size(400, 200), 10_000);
            Assert.Equal((1, new Size(400, 200)), (Ties(its, ours), Inside(host)));
        });
    }

    [Fact]
    public void A_slow_file_is_remembered_even_if_it_was_left_and_a_quick_one_says_nothing()
    {
        Guid slow = Start("init 1 4600"), quick = Start("init 1 800"), patiently = Start("init 1 4600");
        var given = _programs.TakeLast(3).Take(2).Select(program => program.StandardOutput.ReadLineAsync()).ToList();
        OnWindowThread(() =>
        {
            HandlerMemory memory = new() { PatienceMs = 4000 }, patient = new();
            using var shows = New(memory: patient);
            var shown = shows.Loads(File1, patiently);
            memory.Note(quick, "first.doc", started: true, loaded: true, ms: 10_000);
            using PreviewHandlerHost one = New(memory: memory), other = New(memory: memory);
            Within(2000, () => { one.Loads(File1, slow); return true; });
            other.Loads(File1, quick);
            Pump(() => given.TrueForAll(file => file.IsCompleted), 10_000);
            one.Unload();
            other.Unload();
            Pump(() => memory.WhyNot(slow, File1) != null, 15_000);
            Assert.Equal("was slow with this file", memory.WhyNot(slow, File1));
            memory.Note(quick, "second.doc", started: true, loaded: true, ms: 10_000);
            Assert.Equal("was slow with the last files", memory.WhyNot(quick, "third.doc")); // two in a row still
            Pump(() => shown.IsCompleted, 10_000);
            Assert.True(shown.Result, shows.Error);
            Assert.Null(patient.WhyNot(patiently, File1)); // it may take that long again: the window goes on
        });
    }

    [Fact]
    public void Of_a_file_that_was_left_only_what_the_previewer_did_with_it_is_remembered()
    {
        Guid starting = Start("create 1 4600"), stuck = Start("init");
        OnWindowThread(() =>
        {
            var memory = new HandlerMemory();
            using PreviewHandlerHost one = New(memory: memory), other = New(memory: memory);
            one.Loads(File1, starting);
            other.Loads(File2, stuck, patienceMs: 1500);
            Pump(() => false, 1000);
            one.Unload();
            other.Unload();
            Pump(() => memory.WhyNot(stuck, File2) != null, 5000);
            Assert.Equal("could not show this file", memory.WhyNot(stuck, File2));
            OutsideHandler.WaitForAll(10_000);
            Pump(() => false, 200);
            Assert.Null(memory.WhyNot(starting, File1)); // that its program takes long to start has nothing to do with the file
        });
    }

    [Fact]
    public void One_that_turns_calls_away_for_a_moment_is_asked_again()
    {
        Guid busy = Start("nowhere 1 400 +rejects +tells");
        var said = _programs[^1].StandardOutput;
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(Goes(() => host.Loads(File1, busy)), host.Error);
            PostMessageW(Window(host), 0x8003, 0, 0);
            Thread.Sleep(100);
            Within(1200, () => { host.Unload(); return true; });
            Assert.Equal(File1, said.ReadLine());
            var away = said.ReadLineAsync();
            Pump(() => away.IsCompleted, 5000);
            Assert.True(away.IsCompleted, "it was never told to put the file away");
            Assert.Equal("away", away.Result);
        });
    }

    [Fact]
    public void One_that_turns_calls_away_for_long_is_told_to_put_the_file_away_all_the_same()
    {
        Guid busy = Start("nowhere 1 1 +rejects +tells +holds");
        var said = _programs[^1].StandardOutput;
        string first = _dir.File("first.file", [1]), path = _dir.File("some.file", [1]);
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(Goes(() => host.Loads(first, busy)), host.Error); // so it has started
            Assert.True(Goes(() => host.Loads(path, busy, patienceMs: 2000)), host.Error);
            Assert.Equal((first, "away", path), (said.ReadLine(), said.ReadLine(), said.ReadLine()));
            PostMessageW(Window(host), 0x8003, 4000, 0); // it has a question of its own on the screen, say
            Thread.Sleep(100);
            Within(1200, () => { host.Unload(); return true; });
            var away = said.ReadLineAsync();
            Pump(() => away.IsCompleted, 10_000);
            Assert.True(away.IsCompleted, "it was never told to put the file away");
            Assert.Equal("away", away.Result);
            Pump(() => PreviewFrames.Mine().Count == 0, 3000);
            Assert.Empty(PreviewFrames.Mine());
            File.Delete(path);
            Assert.True(Goes(() => host.Loads(first, busy)), host.Error);
        });
    }

    [Theory]
    [InlineData("init")]
    [InlineData("window")]
    [InlineData("preview")]
    public void At_the_end_of_the_app_one_that_still_loads_a_file_has_time_to_put_it_away(string place)
    {
        Guid slow = Start(place + " 1 1500 +tells");
        var said = _programs[^1].StandardOutput;
        OnWindowThread(() =>
        {
            OutsideHandler.WaitForAll(10_000);
            Within(50, () => { OutsideHandler.WaitForAll(10_000); return true; }); // nothing is going on
            var host = New();
            var given = said.ReadLineAsync();
            host.Loads(File1, slow);
            Pump(() => given.IsCompleted && (place == "init" || Window(host) != 0), 10_000);
            Pump(() => false, 200); // now it is there
            Within(1200, () => { host.Dispose(); return true; });
            OutsideHandler.WaitForAll(10_000);
            Assert.Equal(File1, given.Result);
            var away = said.ReadLineAsync();
            Pump(() => away.IsCompleted, 200);
            Assert.True(away.IsCompleted, "it was never told to put the file away");
            Assert.Equal("away", away.Result);
        });
    }

    [Fact]
    public void One_that_is_busy_right_after_the_file_shows_has_put_it_away_all_the_same_when_that_is_to_be_free()
    {
        Guid busy = Start("later 1 300 +again"); // as Word is with a long document
        OnWindowThread(() =>
        {
            using var host = New(settle: 500, patience: 3000);
            Assert.True(host.Load(File1, busy, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => false, 1000);
            Pump(() => !InputTie.Answers(window, 100), 2000);
            host.Unload();
            OutsideHandler.WaitUntilFree(file => file == File1);
            Assert.False(IsWindow(window));
            Pump(() => PreviewFrames.Mine().Count == 0, 2000);
            Assert.Empty(PreviewFrames.Mine());
        });
    }

    [Fact]
    public void One_that_is_busy_for_a_moment_as_the_user_goes_on_has_put_the_file_away_all_the_same_when_that_is_to_be_free()
    {
        Guid busy = Start("told 1 1200");
        OnWindowThread(() =>
        {
            using var host = New(hang: new(AnswerMs: 800, GiveUpMs: 20_000), patience: 3000);
            Assert.True(host.Load(File1, busy, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            Pump(() => false, 1000);
            PostMessageW(window, 0x8000, 0, 0);
            Pump(() => !InputTie.Answers(window, 50), 2000);
            host.Tie()!.Unanswered(50); // the user has clicked beside it
            host.Unload();
            OutsideHandler.WaitUntilFree(file => file == File1);
            Assert.False(IsWindow(window));
        });
    }

    [Fact]
    public void What_one_file_leaves_in_the_window_is_gone_before_the_program_has_the_next()
    {
        Guid previewer = Start("destroy 1 500 waits +leaves");
        var said = _programs[^1].StandardOutput;
        OnWindowThread(() =>
        {
            using var host = New(settle: 500);
            Assert.True(host.Load(File1, previewer, outOfProcess: true, 20_000), host.Error);
            Assert.Equal(File1, said.ReadLine());
            IntPtr window = Window(host);
            var next = said.ReadLineAsync();
            Assert.True(Goes(() => host.Loads(File2, previewer), () => Assert.False(next.IsCompleted && IsWindow(window))), host.Error);
            Assert.Equal((File2, false), (next.Result, IsWindow(window)));
            Assert.Single(PreviewFrames.Mine());
        });
    }

    [Fact]
    public void One_that_reads_the_file_later_gets_it_even_while_the_window_is_busy()
    {
        Guid previewer = Start("nowhere +stream");
        string path = _dir.File("some.file", new byte[12_345]);
        OnWindowThread(() =>
        {
            using var host = New();
            Assert.True(host.Load(path, previewer, outOfProcess: true, 20_000), host.Error);
            IntPtr window = Window(host);
            GC.Collect(); // nothing it needs is left to chance
            PostMessageW(window, 0x8001, 0, 0);
            for (var clock = Stopwatch.StartNew(); GetPropW(window, "Read") == 0 && clock.ElapsedMilliseconds < 20_000; Thread.Sleep(10)) { } // no message gets through here
            Assert.Equal(12_345, GetPropW(window, "Read"));
            host.Unload();
            OutsideHandler.WaitUntilFree(file => file == path);
            File.Delete(path); // nothing holds it
        });
    }

    [Fact]
    public void One_that_is_still_reading_a_file_that_was_left_is_soon_done_with_it()
    {
        Guid reading = Start("nowhere +stream +slowly");
        string big = _dir.File("big.file", new byte[2_000_000]), small = _dir.File("small.file", new byte[10]); // it reads for twenty seconds
        OnWindowThread(() =>
        {
            using var host = New();
            Within(2000, () => { host.Loads(big, reading); return true; });
            Pump(() => false, 800);
            Assert.True(Within(9000, () => Goes(() => host.Loads(small, reading))), host.Error);
            Assert.Equal(small, host.LoadedPath);
            File.Delete(big);
        });
    }

    [Fact]
    public void The_pane_says_loading_until_the_file_shows_and_shows_another_one_meanwhile()
    {
        string ext = Known(Start("preview 2 2000 +again"));
        string first = _dir.File("first" + ext, [1, 2, 3, 0, 4]), second = _dir.File("second" + ext, [1, 2, 3, 0, 4]), text = _dir.File("some.txt", "one"u8.ToArray());
        OnWindowThread(() =>
        {
            using var pane = new PreviewPane { Size = new Size(500, 400) };
            _ = pane.Handle;
            var loading = (Control)typeof(PreviewPane).GetField("_loading", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pane)!;
            bool Said() => (bool)typeof(Control).GetMethod("GetState", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(loading, [2])!; // Visible, though the pane itself isn't
            int shown = 0;
            pane.PreviewShown += (_, _) => shown++;
            Assert.True(Goes(() => Show(first)));
            var host = Assert.IsType<PreviewHandlerHost>(pane.ActiveView);
            Assert.Equal((first, false, 1), (host.LoadedPath, Said(), shown));

            var loads = Show(second);
            Pump(() => Window(host) != 0, 5000);
            Assert.Equal((true, false, 1), (Said(), loads.IsCompleted, shown));
            Assert.True(Goes(() => Show(text)));
            Assert.Equal(("one", false, 2), (pane.CurrentResult?.Text, Said(), shown));
            Assert.True(Goes(() => loads)); // it ends without a word
            Assert.Equal(("one", false, 2), (pane.CurrentResult?.Text, Said(), shown));

            async Task<bool> Show(string path) { await pane.ShowAsync(path); return true; }
        });
    }

    [Fact]
    public void Emptying_the_pane_waits_for_nobody_and_the_file_is_free_soon_after()
    {
        string file = _dir.File("some" + Known(Start("unload 1 1000 +again +holds")), [1, 2, 3, 0, 4]);
        OnWindowThread(() =>
        {
            using var pane = new PreviewPane { Size = new Size(500, 400) };
            _ = pane.Handle;
            Assert.True(Goes(Show));
            Within(800, () => { pane.Clear(); return true; });
            Assert.True(Goes(Show));
            Assert.Equal(file, Assert.IsType<PreviewHandlerHost>(pane.ActiveView).LoadedPath);
            pane.Clear();
            OutsideHandler.WaitUntilFree(path => path == file);
            File.Delete(file);

            async Task<bool> Show() { await pane.ShowAsync(file); return true; }
        });
    }

    /// <summary>An extension whose files that previewer shows.</summary>
    static string Known(Guid previewer)
    {
        var known = (ConcurrentDictionary<string, (Guid, string?)>)typeof(PreviewHandlerRegistry).GetField("_cache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        string ext = "." + previewer.ToString("N");
        known[ext] = (previewer, "Some previewer");
        return ext;
    }

    /// <summary>
    /// Has a file loaded (or something else done) and does what the window does meanwhile, which never has to wait. How it ended.
    /// </summary>
    static bool Goes(Func<Task<bool>> load, Action? meanwhile = null)
    {
        long longest = 0, since = Ran.Value();
        var loads = load();
        while (true)
        {
            Application.DoEvents();
            if (!loads.IsCompleted) meanwhile?.Invoke();
            longest = Math.Max(longest, Ran.Value() - since);
            since = Ran.Value();
            if (loads.IsCompleted) break;
            Thread.Sleep(1);
        }
        Assert.True(longest < 1900, $"the window waited for {longest} ms"); // (on a slow PC .NET takes more than one second to get going)
        return loads.GetAwaiter().GetResult();
    }

    /// <summary>
    /// For how many milliseconds a thread of this program could have run: another one counts them. When it has to wait for its turn
    /// because the computer is busy with other things, so had the window's thread, and that time isn't held against it.
    /// </summary>
    static readonly Lazy<Func<long>> Ran = new(() =>
    {
        double ran = 0;
        new Thread(() =>
        {
            for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(1))
            {
                Volatile.Write(ref ran, ran + Math.Min(clock.Elapsed.TotalMilliseconds, 20));
                clock.Restart();
            }
        }) { IsBackground = true }.Start();
        return () => (long)Volatile.Read(ref ran);
    });

    /// <summary>A window with a pane and a text box. For Windows it is on the screen; nobody sees it, and it takes the keyboard from no other program.</summary>
    sealed class Away : Form
    {
        public readonly PreviewHandlerHost Host;
        public readonly TextBox Box = new() { Bounds = new Rectangle(0, 210, 100, 30) };

        public Away(int giveUp = 20_000)
        {
            Host = New(giveUp, settle: 500);
            (StartPosition, FormBorderStyle, ShowInTaskbar) = (FormStartPosition.Manual, FormBorderStyle.None, false);
            Bounds = new Rectangle(-30_000, -30_000, 700, 300);
            Controls.AddRange([Host, Box]);
            Show();
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return p;
            }
        }
    }

    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr window, bool enabled);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(uint ex, string type, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int how);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? type, string? name);
}
