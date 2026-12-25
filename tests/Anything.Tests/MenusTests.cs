using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Anything.Preview.UI;
using Anything.Tests.Content.Preview;

namespace Anything.Tests;

/// <summary>
/// A menu made for one showing is disposed of when it has closed. Its window can go first, as when the whole app ends for an
/// update: Windows takes the menu's own window away with it, and the menu only learns of it at the next message.
/// </summary>
public sealed class MenusTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_menu_whose_window_closes_first_goes_quietly(bool withSubmenu) => PreviewFixtures.OnWindowThread(() =>
    {
        var window = new Away();
        window.Show();
        var (menu, submenu) = Menu();
        menu.DisposeOnceClosed();
        Open(menu, window);
        if (withSubmenu)
        {
            submenu.ShowDropDown();
            Assert.True(submenu.DropDown.Visible);
        }
        window.Close();
        Assert.False(menu.IsHandleCreated, "the menu's window is still there");
        menu.Close(ToolStripDropDownCloseReason.AppFocusChange); // as WinForms does when it finds another window active, or none
        Pump();
        Assert.True(menu.IsDisposed);
        Assert.Equal(0, Windows());
    });

    [Fact]
    public void A_menu_is_there_until_the_command_chosen_has_run() => PreviewFixtures.OnWindowThread(() =>
    {
        using var window = new Away();
        window.Show();
        var (menu, _) = Menu();
        string ran = "";
        menu.Items[1].Click += (_, _) => ran += menu.IsDisposed ? "too late" : "in time";
        menu.DisposeOnceClosed();
        Open(menu, window);
        menu.Items[1].PerformClick();
        menu.Close(ToolStripDropDownCloseReason.ItemClicked);
        Assert.False(menu.IsDisposed);
        Pump();
        Assert.Equal("in time", ran);
        Assert.True(menu.IsDisposed);
        Assert.Equal(1, Windows());
    });

    [Fact]
    public void No_menu_of_the_app_waits_for_its_own_window()
    {
        string source = Path.Combine(RepoRoot(), "src");
        var menus = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\") && !f.EndsWith(@"\Menus.cs"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"^.*Closed \+= .*BeginInvoke.*$|^.*(\b\w+)\.BeginInvoke\(\1\.Dispose\).*$", RegexOptions.Multiline)
                .Select(m => $"{Path.GetFileName(f)}: {m.Value.Trim()}"));
        Assert.Empty(menus);
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anything.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("The tests run outside the source tree: Anything.sln wasn't found above " + AppContext.BaseDirectory);
    }

    // A menu comes up where there is a screen, whatever its window's place. So nobody sees it.
    static (ContextMenuStrip Menu, ToolStripMenuItem Submenu) Menu()
    {
        var submenu = new ToolStripMenuItem("Sort", null, new ToolStripMenuItem("By name"), new ToolStripMenuItem("By date"));
        submenu.DropDown.Opacity = 0;
        var menu = new ContextMenuStrip { Opacity = 0 };
        menu.Items.AddRange([submenu, new ToolStripMenuItem("Properties")]);
        return (menu, submenu);
    }

    // No window is activated for it: that would take the keyboard from the user, and from other tests that need it.
    static void Open(ContextMenuStrip menu, Form window)
    {
        menu.Show(window, Point.Empty);
        SetWindowLongPtrW(menu.Handle, -8, window.Handle); // GWLP_HWNDPARENT: it belongs to the active window, and here none is
        Pump();
        Assert.True(menu.Visible);
        Assert.Equal(window.Handle, GetWindow(menu.Handle, 4)); // GW_OWNER
    }

    static void Pump()
    {
        for (int i = 0; i < 3; i++)
        {
            SynchronizationContext.Current!.Post(_ => { }, null); // a message for the loop to look at
            Application.DoEvents();
        }
    }

    /// <summary>The forms and menus this thread has windows for.</summary>
    static int Windows()
    {
        int count = 0;
        EnumThreadWindows(GetCurrentThreadId(), (window, _) =>
        {
            if (Control.FromHandle(window) is Form or ToolStripDropDown) count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    /// <summary>For Windows it is on the screen; nobody sees it, and it takes the keyboard from no other program.</summary>
    sealed class Away : Form
    {
        public Away() => (StartPosition, FormBorderStyle, ShowInTaskbar, Bounds) = (FormStartPosition.Manual, FormBorderStyle.None, false, new Rectangle(-30_000, -30_000, 300, 200));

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

    delegate bool Each(IntPtr window, IntPtr l);

    [DllImport("user32.dll")]
    static extern bool EnumThreadWindows(uint thread, Each each, IntPtr l);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    static extern IntPtr SetWindowLongPtrW(IntPtr window, int what, IntPtr value);

    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr window, uint which);
}
