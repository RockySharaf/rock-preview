using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Anything.Core.Phone;

/// <summary>
/// One caller's connection: the one request read from it and the one answer sent, each within the time
/// <see cref="PhoneLimits"/> gives. One request each, so nothing that follows the first can pass for a second. Too slow,
/// gone or cut, it ends with an OperationCanceledException or a SocketException: never an IOException, which so always
/// comes from a file. The times are for the caller: the clock doesn't run while this PC is busy.
/// </summary>
internal sealed class PhoneConnection : IDisposable
{
    /// <summary>The most a request may carry that isn't a file.</summary>
    public const int MaxOtherBody = 64 * 1024;

    readonly Socket _socket;
    readonly PhoneLimits _limits;
    readonly CancellationToken _stop;
    readonly CancellationTokenSource _cut;
    readonly byte[] _head = new byte[PhoneRequest.MaxHead];
    int _have, _taken; // of _head: what has come, and what of it was read
    long _bodyLeft;

    public PhoneConnection(Socket socket, IPAddress caller, PhoneLimits limits, CancellationToken stop)
    {
        (_socket, Caller, _limits, _stop) = (socket, caller, limits, stop);
        _cut = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _socket.NoDelay = true;
    }

    public IPAddress Caller { get; }

    /// <summary>The request, once <see cref="ReadRequestAsync"/> has read a proper one.</summary>
    public PhoneRequest? Request { get; private set; }

    /// <summary>Canceled when the connection is cut or too slow.</summary>
    public CancellationToken Token => _cut.Token;

    /// <summary>Ends the connection now, whatever it is doing. From any thread.</summary>
    public void Cut()
    {
        try { _cut.Cancel(); }
        catch (ObjectDisposedException) { } // it has just ended
    }

    /// <summary>Reads the request's head: 0 with <see cref="Request"/> set, the status to refuse it with, or -1 when the caller left.</summary>
    public async Task<int> ReadRequestAsync()
    {
        _cut.CancelAfter(_limits.Head); // for all of it, however slowly it trickles in
        while (true)
        {
            int looked = _have;
            int n = await _socket.ReceiveAsync(_head.AsMemory(_have), SocketFlags.None, _cut.Token);
            if (n == 0) return -1;
            _have += n;
            int length = PhoneRequest.HeadLength(_head.AsSpan(0, _have), looked);
            if (length < 0) return 400;
            if (length > 0)
            {
                _cut.CancelAfter(Timeout.InfiniteTimeSpan);
                _taken = length;
                Request = PhoneRequest.Parse(_head.AsSpan(0, length), out int refusal);
                _bodyLeft = Request?.ContentLength ?? 0;
                return Request is null ? refusal : 0;
            }
            if (_have == _head.Length) return 431;
        }
    }

    /// <summary>Reads the next part of the file the request carries; 0 once all of it has been read.</summary>
    public async ValueTask<int> ReadBodyAsync(Memory<byte> to)
    {
        if (to.Length > _bodyLeft) to = to[..(int)_bodyLeft];
        if (to.Length == 0) return 0;
        int n = Math.Min(to.Length, _have - _taken); // what came along with the head
        if (n > 0)
        {
            _head.AsMemory(_taken, n).CopyTo(to);
            _taken += n;
        }
        else
        {
            _cut.CancelAfter(_limits.Body);
            n = await _socket.ReceiveAsync(to, SocketFlags.None, _cut.Token);
            if (n == 0) throw new SocketException((int)SocketError.ConnectionReset); // it left before the end of the file
            _cut.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        _bodyLeft -= n;
        return n;
    }

    /// <summary>Answers with a line of text: the status's own name when none is given.</summary>
    public Task AnswerAsync(int status, string? text = null, string more = "")
        => AnswerAsync(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text ?? Reason(status)), more);

    /// <summary>A whole answer. <paramref name="more"/>: further header lines, each with its line break.</summary>
    public async Task AnswerAsync(int status, string type, byte[] body, string more = "")
    {
        byte[] head = Head(status, type, body.Length, more);
        await SendAsync(Request?.Method == "HEAD" ? head : (byte[])[.. head, .. body]);
    }

    /// <summary>The head of an answer whose body follows (<see cref="SendAsync"/>), or in chunks when its length isn't known (<see cref="SendChunkAsync"/>).</summary>
    public ValueTask BeginAnswerAsync(int status, string type, long? length, string more) => SendAsync(Head(status, type, length, more));

    public async ValueTask SendAsync(ReadOnlyMemory<byte> data)
    {
        while (data.Length > 0)
        {
            _cut.CancelAfter(_limits.Answer);
            data = data[await _socket.SendAsync(data, SocketFlags.None, _cut.Token)..];
        }
        _cut.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    /// <summary>Sends a chunk of an answer without a length; an empty one is its end.</summary>
    public ValueTask SendChunkAsync(ReadOnlyMemory<byte> data)
    {
        byte[] size = Encoding.ASCII.GetBytes(data.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n");
        var chunk = new byte[size.Length + data.Length + 2];
        size.CopyTo(chunk, 0);
        data.CopyTo(chunk.AsMemory(size.Length));
        "\r\n"u8.CopyTo(chunk.AsSpan(size.Length + data.Length));
        return SendAsync(chunk);
    }

    /// <summary>
    /// Ends the connection so that the answer arrives. Closing it with some of the request still unread makes Windows
    /// reset it, and the caller can lose the answer with it: so this side's end is announced, and what still comes is read
    /// and dropped, within reason. True when the caller then ended its side too: it has taken the whole answer.
    /// </summary>
    public async Task<bool> FinishAsync(long most, TimeSpan within)
    {
        _cut.CancelAfter(within);
        _socket.Shutdown(SocketShutdown.Send);
        try
        {
            while (most > 0)
            {
                int n = await _socket.ReceiveAsync(_head, SocketFlags.None, _cut.Token);
                if (n == 0) return true;
                most -= n;
            }
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { } // long enough
        return false;
    }

    public void Dispose()
    {
        _socket.Dispose();
        _cut.Dispose();
    }

    static byte[] Head(int status, string type, long? length, string more)
        => Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {Reason(status)}\r\nContent-Type: {type}\r\n"
            + (length is null ? "Transfer-Encoding: chunked\r\n" : string.Create(CultureInfo.InvariantCulture, $"Content-Length: {length}\r\n"))
            + "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n" + more + "Connection: close\r\n\r\n");

    static string Reason(int status) => status switch
    {
        200 => "OK",
        206 => "Partial Content",
        308 => "Permanent Redirect",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        411 => "Length Required",
        413 => "Content Too Large",
        416 => "Range Not Satisfiable",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        505 => "HTTP Version Not Supported",
        _ => "Insufficient Storage", // 507
    };
}
