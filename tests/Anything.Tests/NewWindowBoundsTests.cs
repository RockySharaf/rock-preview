using System.Drawing;
using Anything.Core;

namespace Anything.Tests;

/// <summary>Where a new window opens: cascaded from the window it came from, or moved onto the monitor it was opened on.</summary>
public sealed class NewWindowBoundsTests
{
    static readonly Rectangle Left = new(0, 0, 1920, 1040);      // a monitor's working area (taskbar below)
    static readonly Rectangle Right = new(1920, 0, 2560, 1400);  // a larger one to its right
    const int Step = NewWindowBounds.CascadeStep;

    [Fact]
    public void AWindowFromAnotherSitsAStepDownAndRight()
        => Assert.Equal(new Rectangle(100 + Step, 80 + Step, 1000, 700), NewWindowBounds.Cascade(new Rectangle(100, 80, 1000, 700), Left, Step));

    [Fact]
    public void ACascadeThatWouldRunOffTheMonitorStartsAgainFromTheTopLeft()
    {
        var b = NewWindowBounds.Cascade(new Rectangle(900, 400, 1020, 640), Left, Step);
        Assert.Equal(new Rectangle(0, 0, 1020, 640), b); // at the bottom-right corner: it starts again, not on top of it
        Assert.True(Left.Contains(b));
    }

    [Fact]
    public void ACascadeStartsAgainOnlyOnTheSideThatRunsOff()
    {
        var b = NewWindowBounds.Cascade(new Rectangle(100, 400, 1000, 640), Left, Step);
        Assert.Equal(new Rectangle(100 + Step, 0, 1000, 640), b);
    }

    [Fact]
    public void AWindowFillingTheMonitorWithoutBeingMaximizedIsNotCoveredExactly()
    {
        var b = NewWindowBounds.Cascade(Left, Left, Step);
        Assert.NotEqual(Left, b);
        Assert.Equal(new Rectangle(Step, Step, 1920 - Step, 1040 - Step), b);
        Assert.True(Left.Contains(b));
    }

    [Fact]
    public void ACascadeFromAWindowOnTheSecondMonitorStaysThere()
    {
        var b = NewWindowBounds.Cascade(new Rectangle(2000, 100, 1200, 800), Right, Step);
        Assert.Equal(new Rectangle(2000 + Step, 100 + Step, 1200, 800), b);
    }

    [Fact]
    public void SavedBoundsOnAnotherMonitorMoveOntoTheLaunchMonitorKeepingTheirSize()
    {
        var b = NewWindowBounds.MoveOnto(new Rectangle(2100, 150, 1000, 700), Right, Left);
        Assert.Equal(new Rectangle(180, 150, 1000, 700), b); // as far from the corner as before
    }

    [Fact]
    public void BoundsMovedOntoASmallerMonitorArePushedInside()
    {
        var b = NewWindowBounds.MoveOnto(new Rectangle(3000, 900, 1200, 400), Right, Left);
        Assert.Equal(new Rectangle(1920 - 1200, 1040 - 400, 1200, 400), b);
        Assert.True(Left.Contains(b));
    }

    [Fact]
    public void AWindowLargerThanTheMonitorIsMadeToFit()
    {
        var b = NewWindowBounds.MoveOnto(new Rectangle(1920, 0, 2560, 1400), Right, Left);
        Assert.Equal(Left, b);
    }

    [Theory]
    [InlineData(100, 80, 1000, 700)]     // on the first
    [InlineData(-8, 0, 960, 1040)]       // snapped to the left half: Windows' invisible border hangs over the edge
    [InlineData(-700, 300, 1000, 700)]   // mostly off the left, but 300 pixels of its title row show
    [InlineData(1500, 200, 1200, 800)]   // across both
    [InlineData(2100, 1370, 1000, 700)]  // low on the second: the title row still shows
    public void SavedBoundsStayWhereTheTitleRowCanBeReached(int x, int y, int width, int height)
    {
        var saved = new Rectangle(x, y, width, height);
        Assert.Equal(saved, NewWindowBounds.Reachable(saved, [Left, Right]));
    }

    [Theory]
    [InlineData(1900, 100, 1000, 700, 920, 100)]    // left on a second monitor that is gone: 20 pixels of it show
    [InlineData(-980, 100, 1000, 700, 0, 100)]      // the same on the other side
    [InlineData(100, 1030, 1000, 700, 100, 340)]    // below: only the top edge shows
    [InlineData(100, -690, 1000, 700, 100, 0)]      // above: only the bottom edge shows
    [InlineData(100, -30, 1000, 700, 100, 0)]       // the title row is off the top
    public void SavedBoundsWhoseTitleRowIsOutOfReachArePushedOntoTheScreen(int x, int y, int width, int height, int toX, int toY)
        => Assert.Equal(new Rectangle(toX, toY, width, height), NewWindowBounds.Reachable(new Rectangle(x, y, width, height), [Left]));

    [Fact]
    public void AWindowOutOfReachGoesToTheScreenItIsMostOnOrNearestTo()
    {
        Assert.Equal(new Rectangle(1920, 0, 1000, 700), NewWindowBounds.Reachable(new Rectangle(1850, -500, 1000, 700), [Left, Right]));
        Assert.Equal(new Rectangle(4480 - 1000, 100, 1000, 700), NewWindowBounds.Reachable(new Rectangle(6000, 100, 1000, 700), [Left, Right]));
        Assert.Equal(new Rectangle(6000, 100, 1000, 700), NewWindowBounds.Reachable(new Rectangle(6000, 100, 1000, 700), []));
    }

    [Fact]
    public void BoundsAboveOrLeftOfTheAreaArePushedIn()
        => Assert.Equal(new Rectangle(0, 0, 800, 600), NewWindowBounds.Clamp(new Rectangle(-50, -30, 800, 600), Left));
}
