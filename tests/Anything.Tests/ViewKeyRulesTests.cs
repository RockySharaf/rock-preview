using Anything.Core;

namespace Anything.Tests;

/// <summary>The folder view's keys Rock Preview runs itself (delete and paste), and the ones it leaves to the view.</summary>
public sealed class ViewKeyRulesTests
{
    const int Delete = 0x2E, Insert = 0x2D, V = 0x56, D = 0x44;

    [Fact]
    public void DeleteAndShiftDeleteDelete()
    {
        Assert.Equal(ViewKeyAction.Delete, ViewKeyRules.ForKey(Delete, control: false, shift: false, alt: false));
        Assert.Equal(ViewKeyAction.Delete, ViewKeyRules.ForKey(Delete, control: false, shift: true, alt: false)); // for good
    }

    [Fact]
    public void CtrlVAndShiftInsertPaste()
    {
        Assert.Equal(ViewKeyAction.Paste, ViewKeyRules.ForKey(V, control: true, shift: false, alt: false));
        Assert.Equal(ViewKeyAction.Paste, ViewKeyRules.ForKey(Insert, control: false, shift: true, alt: false));
    }

    [Fact]
    public void TheRestStaysTheViews()
    {
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(V, control: false, shift: false, alt: false));      // type-ahead
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(Insert, control: false, shift: false, alt: false));
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(Insert, control: true, shift: false, alt: false));  // copy
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(V, control: true, shift: true, alt: false));
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(Delete, control: true, shift: false, alt: false));
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(Delete, control: false, shift: false, alt: true));
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(D, control: true, shift: false, alt: false));       // Add to Bookmarks
        Assert.Equal(ViewKeyAction.None, ViewKeyRules.ForKey(V, control: true, shift: false, alt: true));        // AltGr+V types a character
    }
}
