using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Anything.Preview.Interop;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using static Anything.Tests.Content.Preview.PreviewFixtures;

namespace Anything.Tests.Content.Preview;

/// <summary>A test that moves the real mouse and types: only with RP_SCREEN_IT=1, as in GitHub's build (build.yml).</summary>
public sealed class ScreenTheoryAttribute : TheoryAttribute
{
    internal static readonly string? Reason =
        Environment.GetEnvironmentVariable("RP_SCREEN_IT") == "1" ? null : "Uses the screen, the mouse and the keyboard: set RP_SCREEN_IT=1 to run it.";
    public ScreenTheoryAttribute() => Skip = Reason;
}

public sealed class ScreenFactAttribute : FactAttribute
{
    public ScreenFactAttribute() => Skip = ScreenTheoryAttribute.Reason;
}

/// <summary>
/// What needs a finger comes last. Once there was one, a program asks Windows' touch keyboard whenever a text box of its takes the focus,
/// and while it waits for the answer, Windows throws away a click or a key of its now and then: the release of the click that gave it the
/// focus, say. Such a box takes no more letters until the next click.
/// </summary>
public sealed class FingersLast(IMessageSink told) : ITestCaseOrderer
{
    public IEnumerable<T> OrderTestCases<T>(IEnumerable<T> cases) where T : ITestCase =>
        new DefaultTestCaseOrderer(told).OrderTestCases(cases).OrderBy(x => x.DisplayName.Contains("finger: True"));
}

/// <summary>
/// Windows ties the mouse and the keyboard of a window to those of a program with a window in it. Before that was seen to
/// (InputTie), a click beside a previewer that hangs waited nine seconds, or for as long as it hung (measured on GitHub).
/// </summary>
[TestCaseOrderer("Anything.Tests.Content.Preview.FingersLast", "Anything.Tests")]
public sealed partial class PreviewHandlerHostTests
{
    const int AtOnce = 1500, Soon = 600;

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("nowhere")]
    [InlineData("preview")] // hangs while it loads
    [InlineData("later")]   // while it shows
    [InlineData("rect 2")]  // when the pane changes its size
    [InlineData("unload")]  // when the next file is chosen
    public void Real_clicks_and_keys_go_on_beside_a_previewer_that_hangs(string place)
    {
        Guid id = Start(place), good = Start("nowhere");
        bool hangsShowing = place is "later" or "rect 2";
        Play(new(GiveUpMs: 6000), s =>
        {
            Assert.Equal(place != "preview", s.Load(id, 2000));
            if (place == "rect 2") s.Form.Invoke(() => s.Host.Size = new Size(310, 210));
            Thread.Sleep(300);
            s.ClickPreview();
            if (hangsShowing) Assert.True(Until(() => s.Stopped == 1, 15_000));
            if (place == "unload") Assert.True(s.Load(good));
            s.Goes(AtOnce, 'b');
            s.ClickPreview();
            s.Goes(AtOnce, 'c');
            Assert.Equal(hangsShowing ? 1 : 0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("create", 6000)]
    [InlineData("init", 6000)]
    [InlineData("window", 6000)]
    [InlineData("preview", 6000)]
    [InlineData("init", 6000, " +hidden")]
    [InlineData("preview", 6000, " +focus")]
    [InlineData("preview", 6000, " +hidden")]
    [InlineData("init", -1)] // never done
    [InlineData("preview", -1)]
    [InlineData("shown", 6000)] // still at it when it says it is done
    [InlineData("shown", 6000, " +hidden")]
    public void Real_clicks_and_keys_go_on_while_a_previewer_loads(string place, int ms, string takesKeyboard = "")
    {
        Guid slow = Start($"{place} 1 {ms}{takesKeyboard}");
        Play(new(GiveUpMs: 20_000), s =>
        {
            var load = s.Loads(slow, ms < 0 ? 6000 : 30_000);
            foreach (char letter in "bcd") { s.Keeps(letter); Thread.Sleep(300); }
            s.Goes(AtOnce, 'e');
            s.ClickPreview(); // nobody takes this one yet, and once somebody does, it counts no more
            s.Goes(AtOnce, 'f');
            s.Keeps('g');
            Assert.Equal(place == "shown", load.IsCompleted);
            Assert.Equal(ms > 0, load.GetAwaiter().GetResult());
            s.Keeps('h');
            if (ms > 0)
            {
                Assert.True(Until(s.Answers, 9000));
                Thread.Sleep(1000);
                s.Keeps('i');
                s.PassOverPreview(1500); // tied by now, unless it would take the keyboard
                s.Keeps('k');
                s.TypeInPreview('y', pause: 300);
            }
            s.Goes(AtOnce, 'j');
            Assert.Equal(0, s.Stopped);
        }, settle: 500);
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("")]
    [InlineData(" +focus")]
    [InlineData(" +hidden")]
    public void A_click_into_the_preview_gives_it_the_keyboard_as_soon_as_the_file_shows(string takesKeyboard)
    {
        Guid slow = Start("preview 1 2000" + takesKeyboard);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x', pause: 300);
            s.Goes(AtOnce, 'b');
            Thread.Sleep(1500);
            s.Keeps('c');
            s.TypeInPreview('y', pause: 300);
            s.Goes(AtOnce, 'd');
            Assert.Equal(0, s.Stopped);
        }, settle: 500);
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData(2600)] // the click and the letter come before it hangs,
    [InlineData(2720)] // on either side of that,
    [InlineData(3000)] // or after
    public void Keys_reach_a_previewer_and_a_click_beside_it_goes_on_at_once_when_it_hangs_meanwhile(int clickedAt)
    {
        Guid slow = Start("later 25 4000");
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x');
            Until(() => s.Loaded.ElapsedMilliseconds > clickedAt, 5000);
            s.Goes(AtOnce, 'b');
            Until(() => s.Loaded.ElapsedMilliseconds > 9000, 9000); // it has answered again since
            s.TypeInPreview('y');
            s.Goes(AtOnce, 'c');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData(1, false)] // before the mouse leaves it,
    [InlineData(2, false)] // before the button is clicked,
    [InlineData(3, false)] // before the mouse leaves that,
    [InlineData(4, false)] // before the box is clicked,
    [InlineData(5, false)] // or before the letter
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    public void Clicks_and_keys_go_on_whenever_a_previewer_begins_to_hang(int step, bool waits)
    {
        Guid slow = Start("told 1 4000" + (waits ? " waits" : ""));
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x');
            s.HangsAtStep = step;
            s.Goes(3000, 'b');
            s.Goes(AtOnce, 'c');
            Thread.Sleep(7000); // it answers again
            s.TypeInPreview('y');
            s.Goes(AtOnce, 'd');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("later 15 4000")]
    [InlineData("later 15 8000")] // it is taken out of the window meanwhile
    public void The_keyboard_goes_back_to_a_previewer_that_answers_again(string place)
    {
        Guid slow = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x');
            Thread.Sleep(12_000);
            s.TypeInPreview('y', click: false);
            s.Goes(AtOnce, 'b');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("loses 1 4000", 1)] // hangs as it loses the keyboard,
    [InlineData("left 1 4000", 1)] // right after that
    [InlineData("left 1 4000", 2)] // (and a double click)
    [InlineData("left 1 4000", 0)] // (and a click as soon as it answers)
    [InlineData("later 4 4000 waits", 1)]
    [InlineData("later 4 4000 waits", 2)]
    public void A_click_into_a_previewer_that_answers_again_gives_it_the_keyboard(string place, int clicks)
    {
        Guid slow = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x');
            if (place.EndsWith("waits"))
            {
                Until(() => s.Loaded.ElapsedMilliseconds > 700, 5000);
                s.ClickPreview();
            }
            if (place[0] == 'l' && place.EndsWith("waits")) s.Goes(5000, 'b', againEvery: 500);
            else s.Goes(AtOnce, 'b');
            if (clicks == 0) Assert.True(Until(s.Answers, 9000));
            else Thread.Sleep(7000);
            if (clicks == 2) s.ClickPreview();
            s.TypeInPreview('y', pause: clicks == 0 ? 1500 : 200);
            s.Goes(AtOnce, 'c');
            s.TypeInPreview('z');
            s.Goes(AtOnce, 'd');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData(0)] // as with a tap
    [InlineData(20)]
    [InlineData(50)]
    public void A_click_gives_a_previewer_the_keyboard_however_soon_after_the_mouse_has_come(int ms)
    {
        Guid good = Start("nowhere");
        Play(new(GiveUpMs: 20_000), s =>
        {
            for (char letter = 'a'; letter < 'd'; letter++)
            {
                s.Goes(AtOnce, letter);
                Assert.True(s.Load(good));
                Thread.Sleep(800); // the user hasn't come yet, so nothing is tied
                s.ComeAndClick(ms);
                s.TypeInPreview((char)(letter + 10), click: false, pause: 300);
            }
            s.Goes(AtOnce, 'd');
            Assert.Equal(0, s.Stopped);
        }, settle: 500);
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("nowhere", true)]
    [InlineData("nowhere", false)]
    [InlineData("loses 1 4000", true)] // hangs as it loses the keyboard
    [InlineData("nowhere +inner", true)]
    public void Double_clicks_and_drags_beside_a_previewer_with_the_keyboard_are_what_they_were(string place, bool list)
    {
        Guid previewer = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(previewer));
            for (char letter = 'u'; letter < 'x'; letter++)
            {
                s.TypeInPreview(letter);
                s.DoubleClick(list);
                Assert.True(Until(() => (list ? s.Opened : s.Doubles) == letter - 'u' + 1, AtOnce), s.Said + s.Focus());
                Assert.True(Until(s.Answers, 9000)); // one of them hangs the first time
                if (!list) { s.TypeInPreview((char)(letter - 20), click: false, pause: 100); continue; }
                s.TypeInPreview((char)(letter - 10));
                s.Drag();
                Assert.True(Until(() => s.Drags == letter - 'u' + 1, AtOnce), s.Said + s.Focus());
            }
            s.Goes(AtOnce, 'b');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenFact, Trait("Needs", "screen")]
    public void Clicks_beside_a_previewer_with_one_into_it_between_them_are_no_double_click()
    {
        Guid good = Start("nowhere");
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(good));
            s.TypeInPreview('x');
            for (char letter = 'f'; letter < 'j'; letter++)
            {
                s.ClickItem();
                s.TypeInPreview(letter, pause: 150); // in less time than there may be between the two halves of one
            }
            s.ClickItem();
            Thread.Sleep(200);
            Assert.True(s.Opened == 0, $"opened {s.Opened} times; {s.Focus()}");
            s.DoubleClick(list: true);
            Assert.True(Until(() => s.Opened > 0, AtOnce), s.Focus());
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("nowhere", false, true)]
    [InlineData("nowhere", true, true)]
    [InlineData("nowhere", true, false)]
    [InlineData("nowhere +inner", true, true)]
    [InlineData("loses 1 4000", true, true)]
    public void A_double_click_is_one_though_it_brings_another_preview(string place, bool withTheKeyboard, bool another)
    {
        Guid previewer = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(previewer));
            s.Follow(another ? previewer : null);
            for (int nth = 0, slow = 0; nth < 4; nth++)
            {
                if (withTheKeyboard) s.TypeInPreview((char)('k' + nth));
                Thread.Sleep(600); // the last click is long over
                int opened = s.Opened;
                if (s.DoubleClickAcrossTheChange(nth % 2))
                {
                    Assert.True(Until(() => s.Opened > opened, AtOnce), $"{nth}: {s.Said}{s.Focus()}");
                    PressMouse(); // the third press is a first one again
                    Thread.Sleep(100);
                    Assert.Equal(opened + 1, s.Opened);
                }
                else Assert.True(++slow < 3, "This PC takes too long for a double click.");
                Assert.True(another && s.Coming!.Result || Until(() => s.Load(previewer), 9000), s.Host.Error); // busy with the last one for a while
            }
            s.Goes(AtOnce, 'b');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData(false)]
    [InlineData(true)] // with a menu of ours, for a while
    public void The_keyboard_stays_with_a_previewer_when_a_click_beside_it_takes_none(bool menu)
    {
        Guid good = Start("nowhere");
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(good));
            s.TypeInPreview('x');
            for (char letter = 'f'; letter < 'k'; letter++)
            {
                if (menu) s.ChooseFromMenu();
                else s.ClickLabel();
                s.TypeInPreview(letter, click: false, pause: 60);
            }
            Assert.Equal(0, s.Lost);
            s.Goes(AtOnce, 'b');
            Assert.Equal((1, 0), (s.Lost, s.Stopped));
        });
    }

    [ScreenFact, Trait("Needs", "screen")]
    public void A_previewer_that_takes_a_while_over_a_click_has_the_keyboard_after_it()
    {
        Guid slow = Start("click 1 400 waits"); // it answers meanwhile, so nothing but the click itself is in the way
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x', pause: 900);
            s.Goes(AtOnce, 'b');
            s.TypeInPreview('y');
            s.Goes(AtOnce, 'c');
            Assert.Equal(0, s.Stopped);
        }, settle: 500);
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("click 2 4000", true)]
    [InlineData("click 1 4000", false)]
    [InlineData("pressed 2 4000", true)]
    [InlineData("pressed 1 4000", false)]
    [InlineData("pressed 2 4000 waits", true)] // it answers meanwhile, so nothing but the click itself is in the way
    [InlineData("pressed 1 4000 waits", false)]
    [InlineData("wheel 1 4000", true)]
    [InlineData("wheel 1 4000", false)]
    public void Clicks_and_keys_go_on_soon_beside_a_previewer_that_hangs_at_a_click_or_the_wheel(string place, bool withTheKeyboard)
    {
        Guid slow = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.PassOverPreview(1500); // tied by now: one line for all clicks and keys
            if (withTheKeyboard) s.TypeInPreview('x', pause: 600);
            else
            {
                Thread.Sleep(300);
                s.Type('a'); // the last click there was, but not one into the preview
                Thread.Sleep(300);
            }
            if (place[0] != 'w')
            {
                s.ClickPreview();
                if (place[0] == 'p') s.ComeBack(); // until its program hears of the release it has the mouse, and each click is for it
            }
            else
            {
                s.TurnWheelOverPreview();
                if (!withTheKeyboard) Assert.True(s.Type('b', click: false) < Soon, $"{s.Said}{s.Focus()}");
            }
            s.Goes(Soon, 'c');
            s.Goes(AtOnce, 'd');
            Assert.True(Until(s.Answers, 9000));
            if (place.EndsWith("waits")) Thread.Sleep(4000);
            s.TypeInPreview('y');
            s.Goes(AtOnce, 'e');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData(false)]
    [InlineData(true)]
    public void A_key_or_a_click_comes_soon_after_a_turn_of_the_wheel_in_a_previewer_as_the_mouse_came_there(bool click)
    {
        Play(new(GiveUpMs: 20_000), s =>
        {
            foreach (char letter in "bcd")
            {
                s.Type((char)(letter + 5)); // the keyboard is there
                Assert.True(s.Load(Start("wheel 1 1000")));
                s.LeaveMouseOnPreview();
                Assert.True(Until(Tied, 3000), s.Focus());
                s.ComeAndTurnWheel(); // Windows counts it for our thread then, until that program is through with it
                if (click) s.Goes(Soon, letter);
                else Assert.True(s.Type(letter, click: false) < Soon, $"{s.Said}{s.Focus()}");
                Assert.True(Until(s.Answers, 3000));
            }
            Assert.Equal(0, s.Stopped);
        });
    }

    /// <summary>All programs are tied to the window, so there is one line for all clicks and keys.</summary>
    static bool Tied()
    {
        lock (InputTie.Untied) return InputTie.Untied.Count == 0;
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("click 1 400", false)]
    [InlineData("click 1 1200", false)]
    [InlineData("pressed 1 1200", false)]
    [InlineData("pressed 1 1200", true)] // cut off by then, so we have to pass it on, but not before the release: its box takes no letter until that
    [InlineData("pressed 1 1200 waits", true)]
    public void A_key_after_a_click_into_a_previewer_waits_until_that_is_through_with_the_click(string place, bool mouseIsBack)
    {
        Guid slow = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.PassOverPreview(1000);
            // With one that isn't tied yet, no window has the keyboard until it is through, and what is typed meanwhile is lost.
            Assert.True(Until(Tied, 3000), s.Focus());
            if (mouseIsBack)
            {
                s.ClickPreview();
                s.ComeBack();
            }
            s.TypeInPreview('x', click: !mouseIsBack, pause: 100);
            s.Goes(AtOnce, 'b');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("click 2 300", false)]
    [InlineData("click 2 1500", false)]
    [InlineData("click 2 1500", true)]
    public void A_tap_beside_a_previewer_that_is_busy_with_a_click_is_a_whole_click(string place, bool finger)
    {
        Guid slow = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x', pause: 600);
            s.ClickPreview();
            Assert.True(s.Tap(finger) < (finger ? Soon : 4000), $"{s.Said}{s.Focus()}");
            s.Goes(AtOnce, 'b');
            Assert.True(Until(s.Answers, 5000));
            s.TypeInPreview('y');
            s.Goes(AtOnce, 'c');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenFact, Trait("Needs", "screen")]
    public void A_previewer_that_was_busy_has_the_keyboard_after_a_click_beside_it_that_takes_none()
    {
        Guid slow = Start("click 2 1500");
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(slow));
            s.TypeInPreview('x', pause: 600);
            s.ClickPreview();
            s.ClickLabel();
            Assert.True(Until(s.Answers, 5000));
            s.TypeInPreview('y', click: false, pause: 600);
            s.Goes(AtOnce, 'b');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("nowhere +shy", true)]        // no click activates its window
    [InlineData("click 1 5000", false)]       // it hangs in the middle of it
    [InlineData("told 1 6000", false)]        // it hangs already
    [InlineData("told 1 6000 waits", false)]  // it does, and answers all the same
    public void The_keyboard_is_nowhere_for_a_moment_only_after_a_click_into_a_previewer(string place, bool gets)
    {
        Guid previewer = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(previewer));
            if (place.StartsWith("told")) s.HangsAtStep = 1;
            s.ClickPreview();
            Thread.Sleep(500);
            Assert.True(Until(s.InFront, 3000), s.Focus());
            if (gets) s.TypeInPreview('x', click: false);
            else s.Keeps('b');
            s.Goes(AtOnce, 'c');
            Assert.Equal(0, s.Stopped);
        }, settle: 500);
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData(0)]
    [InlineData(1200)]
    public void Another_program_comes_to_the_front_however_long_it_takes(int after)
    {
        Guid good = Start("nowhere");
        var other = Process.Start(new ProcessStartInfo(Program.Value, "window told 1 2500") { UseShellExecute = false })!;
        _programs.Add(other);
        Assert.True(Until(() => { other.Refresh(); return other.MainWindowHandle != 0; }, 10_000));
        nint window = other.MainWindowHandle;
        Play(new(), s =>
        {
            s.LeaveMouseOnPreview();
            Assert.True(s.Load(good));
            Thread.Sleep(after);
            PostMessageW(window, 0x8000, 0, 0);
            Thread.Sleep(50);
            Assert.True(SetForegroundWindow(window)); // as with Alt+Tab
            Thread.Sleep(4000);
            Assert.True(GetForegroundWindow() == window, s.Focus());
            s.Goes(AtOnce, 'b');
        }, settle: 500);
    }

    [ScreenTheory, Trait("Needs", "screen")]
    [InlineData("preview 1 2000 +asks +loudly")] // while it loads
    [InlineData("shown 1 2000 +asks +loudly")]   // right after the file shows
    [InlineData("later 25 2000 +asks +loudly")]
    public void The_window_goes_on_once_a_question_of_a_previewers_is_answered(string place)
    {
        Guid asking = Start(place);
        Play(new(GiveUpMs: 20_000), s =>
        {
            var loads = s.Loads(asking);
            if (place[0] == 'p') Asks(s);
            Assert.True(loads.Result);
            if (place[0] == 's') Asks(s);
            s.PassOverPreview(1500);
            if (place[0] == 'l') { Thread.Sleep(1200); Asks(s); }
            Thread.Sleep(4000);
            s.Keeps('b');
            s.Goes(AtOnce, 'c');
            s.TypeInPreview('y');
            s.Goes(AtOnce, 'd');
            Assert.Equal(0, s.Stopped);
        }, settle: 500);

        void Asks(Stage s)
        {
            Thread.Sleep(1000);
            GetWindowThreadProcessId(GetForegroundWindow(), out uint program);
            Assert.True(program == _programs[^1].Id, "The question doesn't have the keyboard. " + s.Focus());
        }
    }

    [ScreenFact, Trait("Needs", "screen")]
    public void Clicks_go_on_beside_a_previewer_that_waits_for_something_and_still_answers()
    {
        Guid waiting = Start("later 10 9000 waits");
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(waiting));
            Until(() => s.Loaded.ElapsedMilliseconds > 1300, 5000);
            s.ClickPreview(); // holds up all that come after it
            s.Goes(5000, 'b', againEvery: 500);
            s.Goes(AtOnce, 'c');
            Until(() => s.Loaded.ElapsedMilliseconds > 12_000, 15_000);
            s.TypeInPreview('y');
            s.Goes(AtOnce, 'd');
            Assert.Equal(0, s.Stopped);
        });
    }

    [ScreenFact, Trait("Needs", "screen")]
    public void One_can_come_back_from_another_programs_window_to_one_with_a_previewer_that_hangs()
    {
        Guid hanging = Start("later 15 15000");
        _programs.Add(Process.Start(new ProcessStartInfo(Program.Value, "window") { UseShellExecute = false })!);
        Play(new(GiveUpMs: 20_000), s =>
        {
            Assert.True(s.Load(hanging));
            s.TypeInPreview('x');
            Until(() => s.Loaded.ElapsedMilliseconds > 1700, 5000);
            Click(new Point(300, 640)); // the other window
            Thread.Sleep(7000);
            s.Goes(AtOnce, 'b');
            s.ClickPreview();
            s.Goes(AtOnce, 'c');
            Until(() => s.Loaded.ElapsedMilliseconds > 18_500, 15_000); // it has answered again since
            s.TypeInPreview('y');
            Click(new Point(300, 640));
            Thread.Sleep(300);
            s.Goes(AtOnce, 'd');
            Assert.Equal(0, s.Stopped);
        });
    }

    /// <summary>Shows a window with a preview, a button and a text box, and does to it what a person does, from another thread.</summary>
    static void Play(PreviewHandlerHost.HangRules hang, Action<Stage> what, int settle = 0)
    {
        Exception? failure = null;
        OnWindowThread(() =>
        {
            var stage = new Stage(hang, settle);
            stage.Form.Shown += (_, _) => new Thread(() =>
            {
                try
                {
                    stage.Prepare();
                    Assert.True(stage.Press() < 15_000 && stage.Type('a') < 15_000, "The real mouse and keyboard don't reach a window here. " + stage.Where());
                    what(stage);
                }
                catch (Exception e) { failure = e; }
                finally { stage.Form.BeginInvoke(stage.Form.Close); }
            }) { IsBackground = true }.Start();
            using (stage.Form) Application.Run(stage.Form);
            Console.WriteLine(stage.Said);
        });
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>A window with a preview, as the main one is.</summary>
    sealed class Around : Form
    {
        protected override void WndProc(ref Message m)
        {
            InputTie.Hear(m);
            base.WndProc(ref m);
        }
    }

    sealed class Stage
    {
        readonly TextBox _box = new() { Bounds = new Rectangle(400, 40, 200, 30) };
        readonly Button _button = new() { Bounds = new Rectangle(400, 120, 120, 40), Text = "press" };
        readonly Label _label = new() { Bounds = new Rectangle(540, 120, 120, 40), Text = "takes no keyboard" };
        readonly ListView _list = new() { Bounds = new Rectangle(400, 180, 260, 150), View = View.List, Items = { "one", "two" } };
        Point _atBox, _atButton, _atPreview, _atLabel, _atItem;
        IntPtr _window;
        int _pressed, _stopped;
        string _text = "";

        public readonly Form Form = new Around() { TopMost = true, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(150, 150, 700, 400) };
        public readonly PreviewHandlerHost Host;
        public readonly StringBuilder Said = new();
        public readonly Stopwatch Loaded = new();
        public int Stopped => Volatile.Read(ref _stopped);
        public volatile int Doubles, Opened, Drags, Chosen, Changes;

        public Stage(PreviewHandlerHost.HangRules hang, int settle)
        {
            Host = New(hang: hang, settle: settle);
            Host.Location = new Point(10, 10);
            _button.Click += (_, _) => Interlocked.Increment(ref _pressed);
            _box.TextChanged += (_, _) => Volatile.Write(ref _text, _box.Text);
            Host.Stopped += (_, _) => Interlocked.Increment(ref _stopped);
            _label.MouseDoubleClick += (_, _) => Doubles++;
            _label.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) Chosen += Menu(); };
            _list.ItemActivate += (_, _) => Opened++;
            _list.ItemDrag += (_, _) => Drags++;
            Form.Controls.AddRange([Host, _box, _button, _label, _list]);
        }

        public void Prepare() => Form.Invoke(() =>
        {
            if (GetForegroundWindow() != Form.Handle)
            {
                // Windows lets a program come to the front by itself only while Alt is down, once another one is in front.
                keybd_event(0x12, 0, 0, 0);
                SetForegroundWindow(Form.Handle);
                keybd_event(0x12, 0, 2, 0);
                Form.TopMost = false;
                Form.TopMost = true;
            }
            Point Middle(Control c) => c.PointToScreen(new Point(c.Width / 2, c.Height / 2));
            (_atBox, _atButton, _atPreview, _atLabel) = (Middle(_box), Middle(_button), Middle(Host), Middle(_label));
            var item = _list.Items[1].Bounds;
            _atItem = _list.PointToScreen(new Point(item.X + 20, item.Y + item.Height / 2));
        });

        /// <summary>One of Windows' own; what is chosen from it.</summary>
        int Menu()
        {
            nint menu = CreatePopupMenu();
            AppendMenuW(menu, 0, 1, "one");
            AppendMenuW(menu, 0, 2, "two");
            int chosen = TrackPopupMenu(menu, 0x100, _atLabel.X, _atLabel.Y, 0, Form.Handle, 0); // TPM_RETURNCMD
            DestroyMenu(menu);
            return chosen;
        }

        static string Tell(nint w)
        {
            if (w == 0) return "nothing";
            var type = new StringBuilder(100);
            var text = new StringBuilder(100);
            GetClassNameW(w, type, 100);
            GetWindowTextW(w, text, 100);
            GetWindowThreadProcessId(w, out uint program);
            string name = "";
            try { name = Process.GetProcessById((int)program).ProcessName; } catch (ArgumentException) { }
            return $"{name} \"{text}\" {type}";
        }

        /// <summary>What is where the button should be.</summary>
        public string Where()
        {
            GetCursorPos(out var mouse);
            nint there = WindowFromPoint(_atButton);
            return $"Mouse at {mouse}, button at {_atButton}, there: {Tell(there)} in {Tell(GetAncestor(there, 2))}; in front: {Tell(GetForegroundWindow())}; screen {Screen.PrimaryScreen?.Bounds}; "
                + (string)Form.Invoke(() => $"ours: {Form.Bounds}, visible {Form.Visible} {IsWindowVisible(Form.Handle)}, {Form.WindowState}, styles {GetWindowLongW(Form.Handle, -16):X} {GetWindowLongW(Form.Handle, -20):X}, above it: {Above()}");

            string Above()
            {
                var said = new StringBuilder();
                for (nint w = GetWindow(Form.Handle, 3); w != 0; w = GetWindow(w, 3))
                    if (IsWindowVisible(w)) said.Append(Tell(w)).Append($" {GetWindowLongW(w, -20):X}; ");
                return said.ToString();
            }
        }

        /// <summary>Who has the keyboard.</summary>
        public string Focus() => (string)Form.Invoke(() =>
        {
            uint theirs = GetWindowThreadProcessId(_window, 0), ours = GetWindowThreadProcessId(Form.Handle, 0);
            string Of(uint thread)
            {
                var info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
                GetGUIThreadInfo(thread, ref info);
                string Name(nint w) => w == 0 ? "none" : w == Form.Handle ? "ours" : w == _box.Handle ? "the box" : w == Host.Handle ? "the pane" : w == _window ? "the previewer" : GetWindowThreadProcessId(w, 0) == theirs ? "another of the previewer's" : "another";
                return $"active {Name(info.Active)}, focus {Name(info.Focus)}";
            }
            var tie = Host.Tie();
            string fields = tie == null ? "no tie" : string.Join(", ", tie.GetType().GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Select(f => f.GetValue(tie) is System.Collections.ICollection c ? $"{f.Name} {c.Count}" : $"{f.Name} {f.GetValue(tie)}"));
            return $"in our box \"{_box.Text}\"; our thread: {Of(ours)}; the previewer's: {Of(theirs)}; in front {(GetForegroundWindow() == Form.Handle ? "ours" : Tell(GetForegroundWindow()))}; at {Loaded.ElapsedMilliseconds}; stopped {Stopped} {Host.Error}; {fields}";
        });

        public bool Load(Guid previewer, int patience = 15_000) => Loads(previewer, patience).GetAwaiter().GetResult();

        /// <summary>Has a file loaded and doesn't wait for it. (<see cref="Loaded"/> runs from its start until it shows, and anew from then on.)</summary>
        public Task<bool> Loads(Guid previewer, int patience = 15_000)
        {
            _window = 0;
            Loaded.Restart();
            var loads = (Task<bool>)Form.Invoke(() => Host.LoadAsync(@"C:\some\file.doc", previewer, outOfProcess: true, patience));
            return Ends();

            async Task<bool> Ends()
            {
                bool loaded = await loads.ConfigureAwait(false);
                if (loaded) _window = Window(Host);
                Loaded.Restart();
                return loaded;
            }
        }

        /// <summary>Clicks the button until it was pressed; for how long.</summary>
        public long Press(int againEvery = int.MaxValue, bool moves = false)
        {
            int before = Volatile.Read(ref _pressed);
            var clock = Stopwatch.StartNew();
            for (long next = 0; Volatile.Read(ref _pressed) == before && clock.ElapsedMilliseconds < 15_000; Thread.Sleep(5))
            {
                if (clock.ElapsedMilliseconds >= next) { Click(_atButton); next = clock.ElapsedMilliseconds + againEvery; }
                else if (moves && clock.ElapsedMilliseconds > 500) mouse_event(1, (uint)(clock.ElapsedMilliseconds / 10 % 2 == 0 ? 1 : -1), 0, 0, 0);
            }
            Said.Append($"pressed {clock.ElapsedMilliseconds} ms, ");
            return clock.ElapsedMilliseconds;
        }

        /// <summary>
        /// The mouse is put on the button, and the click comes with it, as some programs do it for the user; or a finger taps it. How long until
        /// it was pressed.
        /// </summary>
        public long Tap(bool finger)
        {
            int before = Volatile.Read(ref _pressed);
            var clock = Stopwatch.StartNew();
            if (finger) TapWithFinger(_atButton);
            else
            {
                SetCursorPos(_atButton.X, _atButton.Y);
                PressMouse();
            }
            Until(() => Volatile.Read(ref _pressed) != before, 15_000);
            Said.Append($"tapped {clock.ElapsedMilliseconds} ms, ");
            return clock.ElapsedMilliseconds;
        }

        /// <summary>One that Windows makes up for tests.</summary>
        static void TapWithFinger(Point at)
        {
            Assert.True(InitializeTouchInjection(1, 3), $"no finger: {Marshal.GetLastWin32Error()}"); // one, and nothing is drawn for it
            var finger = new Finger { Type = 2, X = at.X, Y = at.Y, Flags = 0x10006 }; // it comes down
            Assert.True(InjectTouchInput(1, ref finger), $"not down: {Marshal.GetLastWin32Error()}");
            Thread.Sleep(30);
            finger.Flags = 0x40000; // and goes up
            Assert.True(InjectTouchInput(1, ref finger), $"not up: {Marshal.GetLastWin32Error()}");
        }

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        struct Finger
        {
            [FieldOffset(0)] public int Type;
            [FieldOffset(12)] public int Flags;
            [FieldOffset(32)] public int X;
            [FieldOffset(36)] public int Y;
        }

        [DllImport("user32.dll", SetLastError = true)] static extern bool InitializeTouchInjection(uint most, uint feedback);
        [DllImport("user32.dll", SetLastError = true)] static extern bool InjectTouchInput(uint count, ref Finger its);

        /// <summary>The step of a click on the button and a letter for the box before which a "told" previewer stops answering.</summary>
        public int HangsAtStep;

        void Step()
        {
            if (--HangsAtStep != 0) return;
            PostMessageW(_window, 0x8000, 0, 0);
            Thread.Sleep(50);
        }

        void Click(Point at)
        {
            Step();
            Move(at);
            Step();
            PressMouse();
        }

        /// <summary>Types a letter into the box; how long it took to get there. Without the click only if the keyboard is there already.</summary>
        public long Type(char letter, bool click = true)
        {
            var clock = Stopwatch.StartNew();
            if (click) Click(_atBox);
            Thread.Sleep(50);
            Step();
            Key(letter);
            Until(() => Volatile.Read(ref _text).Contains(letter), 15_000);
            Said.Append($"typed {clock.ElapsedMilliseconds} ms; ");
            return clock.ElapsedMilliseconds;
        }

        /// <summary>The keyboard is in the box, and a letter gets there at once.</summary>
        public void Keeps(char letter) => Assert.True(Type(letter, click: false) < AtOnce, $"{Said}{Focus()}");

        public void Goes(int withinMs, char letter, int againEvery = int.MaxValue) =>
            Assert.True(Press(againEvery) < withinMs & Type(letter) < Math.Max(withinMs, AtOnce), $"{Said}{Focus()}");

        public void ClickPreview() => Click(_atPreview);

        public void TurnWheelOverPreview()
        {
            Move(_atPreview);
            TurnWheel();
        }

        /// <summary>The mouse comes from the button, and its wheel is turned at once.</summary>
        public void ComeAndTurnWheel()
        {
            Move(_atButton, 130);
            Move(_atPreview, 0);
            TurnWheel();
        }

        static void TurnWheel()
        {
            mouse_event(0x800, 0, 0, unchecked((uint)-120), 0);
            Thread.Sleep(100);
        }

        public void ClickLabel() => Click(_atLabel);

        public void ClickItem() => Click(_atItem);

        public void DoubleClick(bool list)
        {
            Click(list ? _atItem : _atLabel);
            PressMouse();
        }

        /// <summary>The file on its way since something in the list was chosen last.</summary>
        public volatile Task<bool>? Coming;

        /// <summary>From now on another file comes a little after something else in the list is chosen, as in the app: with a previewer or without.</summary>
        public void Follow(Guid? previewer) => Form.Invoke(() =>
        {
            var soon = new System.Windows.Forms.Timer { Interval = 120 };
            _list.SelectedIndexChanged += (_, _) => { soon.Stop(); soon.Start(); };
            soon.Tick += (_, _) =>
            {
                soon.Stop();
                if (previewer is { } its) Coming = Loads(its); else Host.Unload();
                Changes++;
            };
        });

        /// <summary>The second press comes right after the preview has changed. False if that took too long for a double click.</summary>
        public bool DoubleClickAcrossTheChange(int item)
        {
            var at = (Point)Form.Invoke(() => _list.PointToScreen(_list.Items[item].Bounds.Location + new Size(20, _list.Items[item].Bounds.Height / 2)));
            int before = Changes;
            Move(at);
            var clock = Stopwatch.StartNew();
            PressMouse();
            Until(() => Changes > before, 2000);
            long ms = clock.ElapsedMilliseconds;
            PressMouse();
            return ms < SystemInformation.DoubleClickTime - 50;
        }

        public void Drag()
        {
            Move(_atItem);
            mouse_event(2, 0, 0, 0, 0);
            for (int i = 1; i <= 20; i++) { SetCursorPos(_atItem.X + 2 * i, _atItem.Y + 2 * i); Thread.Sleep(5); }
            mouse_event(4, 0, 0, 0, 0);
            Thread.Sleep(30);
        }

        /// <summary>The second item of the menu, by the keyboard.</summary>
        public void ChooseFromMenu()
        {
            int before = Chosen;
            Move(_atLabel);
            mouse_event(8, 0, 0, 0, 0);
            mouse_event(16, 0, 0, 0, 0);
            Thread.Sleep(400);
            foreach (byte key in new byte[] { 0x28, 0x28, 0x0D }) { keybd_event(key, 0, 0, 0); keybd_event(key, 0, 2, 0); Thread.Sleep(30); }
            Assert.True(Until(() => Chosen == before + 2, AtOnce), $"{Chosen - before} was chosen. {Focus()}");
        }

        /// <summary>How often the previewer has heard that it lost the keyboard.</summary>
        public int Lost => (int)GetPropW(_window, "Lost");

        public void ComeAndClick(int ms)
        {
            SetCursorPos(_atPreview.X, _atPreview.Y);
            Thread.Sleep(ms);
            PressMouse();
        }

        public void LeaveMouseOnPreview() => Move(_atPreview);

        /// <summary>The mouse goes from the preview to the button, no quicker than a person's, and rests there for a moment.</summary>
        public void ComeBack()
        {
            Thread.Sleep(200);
            Move(_atButton, 200);
        }

        /// <summary>The mouse comes to the preview, stays there for a moment and goes back, without a click.</summary>
        public void PassOverPreview(int ms)
        {
            Move(_atPreview);
            Thread.Sleep(ms);
            Move(_atBox);
        }

        public bool Answers() => InputTie.Answers(_window, 100);

        public bool InFront() => GetForegroundWindow() == GetAncestor(_window, 2);

        /// <summary>Its program is tied to the window within a tenth of a second or so after the mouse has come.</summary>
        public void TypeInPreview(char letter, bool click = true, int pause = 200)
        {
            if (click) ClickPreview();
            Thread.Sleep(pause);
            Said.Append(InFront() ? "" : $"typed with {Tell(GetForegroundWindow())} in front; ");
            Key(letter);
            Assert.True(Until(() => InPreview().Contains(letter), 3000), $"{Said}{letter} is not in \"{InPreview()}\"; {Focus()}");
        }

        /// <summary>What its box has taken so far.</summary>
        public string InPreview()
        {
            var text = new StringBuilder(100);
            return SendMessageTimeoutW(_window, 0xD, 100, text, 2, 500, out _) != 0 ? text.ToString() : "";
        }
    }

    static bool Until(Func<bool> what, int ms)
    {
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < ms; Thread.Sleep(5)) if (what()) return true;
        return what();
    }

    static void Click(Point at)
    {
        Move(at);
        PressMouse();
    }

    /// <summary>As a real mouse goes there. (Of one that SetCursorPos has put there Windows may know only later, and take a click for one at the old place.)</summary>
    static void Move(Point to, int ms = 30)
    {
        var screen = Screen.PrimaryScreen!.Bounds;
        mouse_event(0x8001, (uint)((to.X * 65536 + screen.Width / 2) / screen.Width), (uint)((to.Y * 65536 + screen.Height / 2) / screen.Height), 0, 0);
        Thread.Sleep(ms);
    }

    static void PressMouse()
    {
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        Thread.Sleep(30);
    }

    static void Key(char letter)
    {
        byte key = (byte)char.ToUpperInvariant(letter);
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, 2, 0);
    }

    [DllImport("user32.dll")] static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(nint menu, uint flags, nint id, string text);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int none, nint window, nint nothing);
    [DllImport("user32.dll")] static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern int GetWindowLongW(nint window, int which);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point at);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point at);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint window, uint which);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint message, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder name, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint window, StringBuilder text, int size);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, nint extra);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, nint extra);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint SendMessageTimeoutW(nint window, uint message, nint size, StringBuilder text, uint flags, uint ms, out nint result);
}
