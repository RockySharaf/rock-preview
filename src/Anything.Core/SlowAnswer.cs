using System.Runtime.InteropServices;

namespace Anything.Core;

/// <summary>
/// Something asked on a thread of its own because its answer may take long: a folder on another computer that is switched
/// off keeps whoever asks waiting for 20 seconds or more. The window waits a moment for the answer, then goes on and takes
/// it when it comes. The thread is of the kind Windows' shell needs (STA), ends by itself whenever Windows gives up, and
/// never holds up the app's exit.
/// </summary>
public sealed class SlowAnswer<T> where T : class
{
    readonly TaskCompletionSource<T?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ManualResetEvent _came = new(false);

    /// <param name="name">The thread's name, for whoever looks at the app in a debugger.</param>
    /// <param name="ask">Asks; null, or an exception, when there is nothing to tell.</param>
    public SlowAnswer(string name, Func<T?> ask)
    {
        var thread = new Thread(() =>
        {
            T? answer = null;
            try { answer = ask(); }
            catch (Exception) { }
            _answer.SetResult(answer);
            _came.Set();
        })
        { IsBackground = true, Name = name };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>The answer, whenever it comes.</summary>
    public Task<T?> Answer => _answer.Task;

    /// <summary>
    /// Whether the answer comes within this time, for which the calling thread stands still. Unlike .NET's own waits, which
    /// on a window's thread let calls from other programs in, nothing else runs on it meanwhile.
    /// </summary>
    public bool CameWithin(TimeSpan wait) => SlowAnswerNative.WaitForSingleObject(_came.SafeWaitHandle, (uint)wait.TotalMilliseconds) == 0;
}

file static class SlowAnswerNative
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(SafeHandle handle, uint milliseconds);
}
