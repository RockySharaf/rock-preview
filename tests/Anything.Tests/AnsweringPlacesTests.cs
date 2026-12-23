using Anything.Core;

namespace Anything.Tests;

/// <summary>Files dragged over folders on other computers: nothing waits for one, and it takes drops once it has answered.</summary>
public class AnsweringPlacesTests
{
    static bool Soon(Func<bool> what) => SpinWait.SpinUntil(what, TimeSpan.FromSeconds(10));

    [Fact]
    public void AFolderOnThisPcIsNeverAskedAbout()
    {
        var places = new AnsweringPlaces(_ => throw new InvalidOperationException("asked"));
        Assert.True(places.Answers(Environment.SystemDirectory));
        Assert.True(places.Answers("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"));
    }

    [Fact]
    public void AFolderElsewhereTakesDropsOnceItsComputerHasAnswered()
    {
        using var up = new ManualResetEventSlim();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var places = new AnsweringPlaces(share => { asked.Enqueue(share); up.Wait(); return true; });
        Assert.False(places.Answers(@"\\nas\photos\2026")); // at once, with the computer still being asked
        Assert.False(places.Answers(@"\\nas\photos\2025\Summer"));
        up.Set();
        Assert.True(Soon(() => places.Answers(@"\\nas\photos\2026")));
        Assert.True(places.Answers(@"\\NAS\Photos\2025\Summer")); // the same share: known now
        Assert.Equal([@"\\nas\photos"], asked);
    }

    [Fact]
    public void AComputerThatDoesNotAnswerIsAskedAgainOnlyInTheNextDrag()
    {
        int asked = 0;
        var places = new AnsweringPlaces(_ => Interlocked.Increment(ref asked) == 2);
        Assert.False(places.Answers(@"\\nas\photos"));
        Assert.False(SpinWait.SpinUntil(() => places.Answers(@"\\nas\photos"), TimeSpan.FromMilliseconds(300)));
        Assert.Equal(1, asked);
        places.Forget();
        Assert.True(Soon(() => places.Answers(@"\\nas\photos")));
        Assert.Equal(2, asked);
    }

    [Fact]
    public void AQuestionStillOpenIsNotAskedASecondTime()
    {
        using var up = new ManualResetEventSlim();
        int asked = 0;
        var places = new AnsweringPlaces(_ => { Interlocked.Increment(ref asked); up.Wait(); return true; });
        for (int i = 0; i < 5; i++) // the drag leaves the window and comes back
        {
            Assert.False(places.Answers(@"\\nas\photos"));
            places.Forget();
        }
        up.Set();
        Assert.True(Soon(() => places.Answers(@"\\nas\photos")));
        Assert.Equal(1, asked);
    }
}
