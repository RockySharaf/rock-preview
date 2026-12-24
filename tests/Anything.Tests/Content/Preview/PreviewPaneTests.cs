using System.Drawing;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Anything.Preview;
using Anything.Preview.Interop;
using Anything.Preview.UI;

namespace Anything.Tests.Content.Preview;

/// <summary>What the pane does with the file it shows: lets go of it, never downloads it by itself, never waits twice for a slow previewer.</summary>
public sealed class PreviewPaneTests
{
    static readonly Guid Word = new("84F66100-FF7C-4FB4-B0C0-02CD7FB668FE"), Excel = new("00020827-0000-0000-C000-000000000046");

    [Fact]
    public void A_released_file_is_loaded_afresh_the_next_time()
    {
        using var folder = new TempFolder();
        string path = folder.File("notes.txt", "one"u8.ToArray());
        PreviewFixtures.OnWindowThread(() =>
        {
            using var pane = New();
            Wait(pane.ShowAsync(path));
            Assert.Equal("one", pane.CurrentResult?.Text);

            pane.ReleaseFile();
            Assert.Null(pane.CurrentPath);
            Assert.Null(pane.CurrentResult);
            Assert.Null(pane.ActiveView);
            File.Delete(path); // nothing holds it

            File.WriteAllText(path, "two");
            Wait(pane.ShowAsync(path));
            Assert.Equal("two", pane.CurrentResult?.Text);
        });
    }

    [Fact]
    public void Releasing_drops_a_file_that_is_still_loading()
    {
        using var folder = new TempFolder();
        string path = folder.File("notes.txt", "one"u8.ToArray());
        PreviewFixtures.OnWindowThread(() =>
        {
            using var pane = New();
            var loading = pane.ShowAsync(path);
            pane.ReleaseFile();
            Wait(loading);
            Assert.Null(pane.CurrentResult);
            Assert.Null(pane.CurrentPath);
        });
        PreviewFixtures.OnWindowThread(() =>
        {
            var pane = New();
            pane.Dispose();
            pane.ReleaseFile(); // the window went first
        });
    }

    [Fact]
    public void An_online_only_file_is_not_opened_until_the_user_says_so()
    {
        using var folder = new TempFolder();
        string path = folder.File("cloud.txt", "from the cloud"u8.ToArray()), other = folder.File("here.txt", "here"u8.ToArray());
        File.SetAttributes(path, FileAttributes.Offline); // what a file whose contents are elsewhere carries
        PreviewFixtures.OnWindowThread(() =>
        {
            using var pane = New();
            // Nobody else can open it now: any try would fail, and the card would say why.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Wait(pane.ShowAsync(path));
            Assert.True(pane.CurrentResult?.OnlineOnly);
            Assert.Null(pane.CurrentResult!.HexDump);
            Assert.DoesNotContain(pane.CurrentResult.Metadata, kv => kv.Key == "Error");
            Assert.Contains(pane.CurrentResult.Metadata, kv => kv.Key == "Size");
            Assert.Contains("online only", Banner(pane).BannerText);
            Assert.Equal("Download and preview", Banner(pane).LinkText);

            pane.FollowBanner();
            Until(() => pane.CurrentResult is { OnlineOnly: false });
            Assert.Equal("from the cloud", pane.CurrentResult?.Text);
            Assert.Null(Banner(pane).LinkText);

            // The answer was for that file, that time.
            Wait(pane.ShowAsync(other));
            Assert.Equal("here", pane.CurrentResult?.Text);
            Wait(pane.ShowAsync(path));
            Assert.True(pane.CurrentResult?.OnlineOnly);
        });
        File.SetAttributes(path, FileAttributes.Normal);
    }

    [Fact]
    public void A_match_in_an_online_only_file_does_not_download_it_either()
    {
        using var folder = new TempFolder();
        string path = folder.File("cloud.txt", "from the cloud"u8.ToArray());
        File.SetAttributes(path, FileAttributes.Offline);
        PreviewFixtures.OnWindowThread(() =>
        {
            using var pane = New();
            var match = new PreviewMatch("cloud", line => line.IndexOf("cloud", StringComparison.Ordinal) is >= 0 and var at ? [(at, 5)] : []);
            Wait(pane.ShowAsync(path, match));
            Assert.True(pane.CurrentResult?.OnlineOnly);

            pane.FollowBanner(); // and then the match is shown as in any other file
            Until(() => pane.CurrentResult is { OnlineOnly: false });
            Assert.Equal((1, 9), Assert.IsType<TextView>(pane.ActiveView).CurrentMatch);
        });
        File.SetAttributes(path, FileAttributes.Normal);
    }

    [Fact]
    public void A_file_whose_previewer_was_slow_is_not_given_to_it_again()
    {
        var memory = new HandlerMemory();
        memory.Note(Word, "a.docx", started: true, loaded: true, ms: 800);
        Assert.Null(memory.WhyNot(Word, "a.docx"));

        // Asked for with "Show original": longer than the previewer gets otherwise.
        memory.Note(Word, "a.docx", started: true, loaded: true, ms: 40_000);
        Assert.Equal("was slow with this file", memory.WhyNot(Word, "A.DOCX"));
        Assert.Null(memory.WhyNot(Word, "b.docx")); // once can be the program starting

        memory.Note(Word, "a.docx", started: true, loaded: true, ms: 800); // and quick this time
        Assert.Null(memory.WhyNot(Word, "a.docx"));
    }

    [Fact]
    public void Only_a_previewer_that_the_window_waits_for_is_slow_after_a_few_seconds()
    {
        var memory = new HandlerMemory();
        foreach (string file in new[] { "a.docx", "b.docx", "c.docx" }) memory.Note(Word, file, started: true, loaded: true, ms: 14_000);
        Assert.Null(memory.WhyNot(Word, "a.docx")); // the window goes on: it may take that long again
        Assert.Null(memory.WhyNot(Word, "d.docx"));

        memory.Note(Word, "a.docx", started: true, loaded: true, ms: 14_000, heldMs: 3900);
        Assert.Null(memory.WhyNot(Word, "a.docx"));
        memory.Note(Word, "a.docx", started: true, loaded: true, ms: 4100, heldMs: 4100);
        Assert.Equal("was slow with this file", memory.WhyNot(Word, "a.docx"));
    }

    [Fact]
    public void A_previewer_slow_twice_in_a_row_is_left_out_until_it_is_quick()
    {
        var memory = new HandlerMemory();
        memory.Note(Word, "a.docx", started: true, loaded: true, ms: 20_000);
        memory.Note(Word, "b.docx", started: true, loaded: false, ms: 2_000);
        Assert.Equal("could not show the last files", memory.WhyNot(Word, "c.docx"));
        Assert.Null(memory.WhyNot(Excel, "c.xlsx"));

        memory.Note(Word, "c.docx", started: true, loaded: true, ms: 500);
        Assert.Null(memory.WhyNot(Word, "d.docx"));
        Assert.Equal("was slow with this file", memory.WhyNot(Word, "a.docx"));

        memory.Note(Word, "d.docx", started: true, loaded: true, ms: 20_000);
        Assert.Null(memory.WhyNot(Word, "e.docx")); // two in a row, counted anew
    }

    [Fact]
    public void A_previewer_that_took_long_not_to_start_is_not_started_again()
    {
        var memory = new HandlerMemory();
        memory.Note(Word, "a.docx", started: false, loaded: false, ms: 30_000);
        Assert.Equal("could not be started", memory.WhyNot(Word, "b.docx"));

        // One that says no at once keeps nobody waiting: the next file may still work.
        memory.Note(Excel, "a.xlsx", started: false, loaded: false, ms: 2);
        memory.Note(Excel, "b.xlsx", started: true, loaded: false, ms: 40);
        Assert.Null(memory.WhyNot(Excel, "b.xlsx"));
    }

    static PreviewPane New()
    {
        var pane = new PreviewPane { Size = new Size(500, 400), AllowPreviewHandlers = false };
        _ = pane.Handle;
        return pane;
    }

    static MatchBanner Banner(PreviewPane pane) =>
        (MatchBanner)typeof(PreviewPane).GetField("_banner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pane)!;

    static void Wait(Task task)
    {
        Until(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    static void Until(Func<bool> done)
    {
        for (long end = Environment.TickCount64 + 30_000; !done(); Thread.Sleep(5))
        {
            Assert.True(Environment.TickCount64 < end, "nothing after 30 seconds");
            Application.DoEvents();
        }
    }
}
