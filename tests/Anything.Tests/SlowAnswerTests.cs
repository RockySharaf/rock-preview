using Anything.Core;

namespace Anything.Tests;

/// <summary>What another computer is asked, on a thread of its own: the window waits a moment for it, no longer.</summary>
public sealed class SlowAnswerTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task An_answer_that_comes_at_once_is_there()
    {
        var answer = new SlowAnswer<string>("Test", () => "the folder");
        Assert.True(answer.CameWithin(Long));
        Assert.Equal("the folder", await answer.Answer);
    }

    [Fact]
    public async Task A_slow_one_isn_t_waited_for_and_comes_later()
    {
        using var server = new ManualResetEventSlim();
        var answer = new SlowAnswer<string>("Test", () => { server.Wait(); return "the folder"; });
        Assert.False(answer.CameWithin(TimeSpan.FromMilliseconds(50)));
        Assert.False(answer.Answer.IsCompleted);
        server.Set();
        Assert.Equal("the folder", await answer.Answer.WaitAsync(Long));
        Assert.True(answer.CameWithin(TimeSpan.Zero));
    }

    [Fact]
    public async Task One_that_fails_has_nothing_to_tell()
    {
        var answer = new SlowAnswer<string>("Test", () => throw new IOException());
        Assert.True(answer.CameWithin(Long));
        Assert.Null(await answer.Answer);
    }

    [Fact]
    public async Task It_is_asked_on_a_thread_the_shell_can_be_used_on_that_never_holds_up_the_exit()
    {
        var answer = new SlowAnswer<string>("Test", () => $"{Thread.CurrentThread.GetApartmentState()}, background {Thread.CurrentThread.IsBackground}, pool {Thread.CurrentThread.IsThreadPoolThread}");
        Assert.Equal("STA, background True, pool False", await answer.Answer.WaitAsync(Long));
    }
}
