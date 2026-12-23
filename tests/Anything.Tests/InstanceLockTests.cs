using System.Security.AccessControl;
using System.Security.Principal;
using Anything.Core;

namespace Anything.Tests;

/// <summary>One copy runs at a time, and a lock another account made neither crashes a start nor passes for one of ours.</summary>
public sealed class InstanceLockTests
{
    static string Name() => @"Local\RockPreview.Tests." + Guid.NewGuid().ToString("N");

    /// <summary>Runs <paramref name="action"/> on a thread of its own: a thread that has a mutex could take it again.</summary>
    static T Elsewhere<T>(Func<T> action)
    {
        T result = default!;
        var t = new Thread(() => result = action());
        t.Start();
        t.Join();
        return result;
    }

    [Fact]
    public void The_first_has_it_and_a_second_is_told_one_runs()
    {
        string name = Name();
        using (var first = InstanceLock.Take(name, TimeSpan.Zero))
        {
            Assert.True(first.Owned);
            Assert.False(first.NotOurs);
            var (owned, notOurs) = Elsewhere(() => { using var second = InstanceLock.Take(name, TimeSpan.Zero); return (second.Owned, second.NotOurs); });
            Assert.False(owned);
            Assert.False(notOurs); // it is known to be running: the second start ends, as always
        }
        Assert.True(Elsewhere(() => { using var next = InstanceLock.Take(name, TimeSpan.Zero); return next.Owned; }));
    }

    [Fact]
    public void A_restarted_copy_waits_for_the_one_before_it()
    {
        string name = Name();
        using var held = new ManualResetEventSlim();
        var before = new Thread(() =>
        {
            using var first = InstanceLock.Take(name, TimeSpan.Zero);
            held.Set();
            Thread.Sleep(300);
        });
        before.Start();
        held.Wait();
        Assert.True(Elsewhere(() => { using var next = InstanceLock.Take(name, TimeSpan.FromSeconds(30)); return next.Owned; }));
        before.Join();
    }

    [Fact]
    public void A_lock_this_account_may_not_open_is_not_ours_and_is_taken_once_it_is_gone()
    {
        // What a copy run with another account's password leaves this one: a mutex it isn't let into.
        string name = Name();
        var others = new MutexSecurity();
        others.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        var theirs = MutexAcl.Create(false, name, out bool made, others);
        Assert.True(made);
        Assert.Throws<UnauthorizedAccessException>(() => new Mutex(false, name).Dispose()); // what ended every start

        using (var mine = InstanceLock.Take(name, TimeSpan.Zero))
        {
            Assert.False(mine.Owned);
            Assert.True(mine.NotOurs);
        }
        var closing = new Thread(() => { Thread.Sleep(300); theirs.Dispose(); });
        closing.Start();
        using (var mine = InstanceLock.Take(name, TimeSpan.FromSeconds(30))) Assert.True(mine.Owned);
        closing.Join();
    }

    [Fact]
    public void A_name_taken_by_something_that_isnt_a_lock_is_not_ours()
    {
        string name = Name();
        using var something = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        using var mine = InstanceLock.Take(name, TimeSpan.Zero);
        Assert.False(mine.Owned);
        Assert.True(mine.NotOurs);
    }
}
