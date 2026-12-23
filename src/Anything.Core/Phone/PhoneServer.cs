using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Anything.Core.Content.Indexing;
using Anything.Core.Indexing;
using Microsoft.Win32.SafeHandles;

namespace Anything.Core.Phone;

/// <summary>
/// The small web server a phone's browser sends files to and gets files from, written to be attacked: anybody on the same
/// network can reach it. It listens on one private address of this PC, only while it is wanted, and answers nothing
/// without the random code its address carries. The first phone to use the code owns it, until <see cref="NewCode"/>.
/// The phone can only have what is on the list (<see cref="Offer"/>), by a random id, and can only add files to
/// <see cref="Folder"/>. Nothing is logged or remembered. It is plain http, as phones warn about a home-made certificate
/// with a full page: who listens in on the network can read along, which the window and the page say.
/// The window asks for <see cref="View"/> when it wants to know what goes on; nothing here ever calls it.
/// </summary>
public sealed class PhoneServer : IDisposable
{
    /// <summary>The most files and folders on the list.</summary>
    public const int MaxOffers = 500;

    /// <summary>Why it won't start for an administrator: whoever got the better of it would have those rights.</summary>
    public const string NotAsAdministrator = "RShare doesn't run while Rock Preview runs as administrator. Start Rock Preview the normal way to use it.";

    const string Html = "text/html; charset=utf-8", Bytes = "application/octet-stream";
    const int BufferSize = 128 * 1024;

    /// <summary>One code: from the moment it is shown until another takes its place or the server stops.</summary>
    sealed class Session(IPEndPoint here)
    {
        public readonly bool Loopback = IPAddress.IsLoopback(here.Address);
        public readonly string Host = here.ToString();
        public readonly string Code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        public readonly CancellationTokenSource Stop = new();
        public readonly Dictionary<IPAddress, int> WrongTries = [], Connections = [];
        public readonly HashSet<Task> Running = [];
        public readonly List<PhoneTransfer> Transfers = [];
        public readonly Dictionary<string, (string Tag, List<(long Start, long End)> Parts)> Arrived = []; // by the offer's id
        public IPAddress? Phone;
        public string? Device;
        public string? Over; // once it is: "code" when another took its place, "closed" when the server stopped

        public string Origin => "http://" + Host;
        public string Url => $"{Origin}/{Code}/";
    }

    readonly object _gate = new(), _startGate = new(); // the second one: only one Start at a time
    readonly string _computer;
    readonly PhoneLimits _limits;

    // All of these under _gate.
    Socket? _listener;
    Session? _session;
    string _folder;
    string? _said; // the last thing that happened
    long _lastUse;
    PhoneOffer[] _offers = [];
    PhoneArrival[] _arrivals = [];
    int _version; // of the list the phone has
    TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long _room = -1, _looked = -10_000;
    bool _looking, _disposed;

    /// <param name="computer">This PC's name, for the top of the phone's page.</param>
    /// <param name="folder">Where the phone's files are saved.</param>
    public PhoneServer(string computer, string folder) : this(computer, folder, new PhoneLimits()) { }

    internal PhoneServer(string computer, string folder, PhoneLimits limits) => (_computer, _folder, _limits) = (computer, folder, limits);

    /// <summary>Where the phone's files are saved; one that is coming already goes where it was to go.</summary>
    public string Folder
    {
        get { lock (_gate) return _folder; }
        set { lock (_gate) (_folder, _room, _looked) = (value, -1, -10_000); }
    }

    /// <summary>What there is to show now.</summary>
    public PhoneView View()
    {
        lock (_gate)
        {
            string state = _session is null ? _said ?? ""
                : _session.Transfers.Count > 0 ? PhoneStatus.Moving(_session.Transfers)
                : _said ?? (_session.Device is { } device ? "Connected: " + device : PhoneStatus.Waiting);
            return new PhoneView(_session?.Url, state, _session?.Phone is not null, _offers, _arrivals);
        }
    }

    // ---- starting and stopping -----------------------------------------------------------------------------

    /// <summary>
    /// Listens on <paramref name="address"/>, one of this PC's own, with a new code; what ran before stops. Null when it
    /// does, otherwise a sentence that says why it can't.
    /// </summary>
    public string? Start(IPAddress address)
    {
        if (!PhoneNetwork.IsPrivate(address) && !IPAddress.IsLoopback(address)) return "This network can be reached from the internet, so it isn't used.";
        if (Environment.IsPrivilegedProcess && !_limits.AllowAdministrator) return NotAsAdministrator;
        Socket? listener;
        lock (_startGate)
        {
            Stop();
            listener = Listen(address, out string? problem);
            if (listener is null) return problem;
            lock (_gate)
            {
                if (_disposed)
                {
                    listener.Dispose();
                    return "";
                }
                _listener = listener;
                _session = new Session((IPEndPoint)listener.LocalEndPoint!);
                _said = null;
                _lastUse = Environment.TickCount64;
            }
        }
        // On the thread pool: nothing below comes back to the window's thread.
        _ = Task.Run(() => AcceptAsync(listener));
        _ = Task.Run(() => StopWhenIdleAsync(listener));
        return null;
    }

    static Socket? Listen(IPAddress address, out string? problem)
    {
        int[] ports = [.. Enumerable.Range(PhoneLimits.FirstPort, PhoneLimits.LastPort - PhoneLimits.FirstPort + 1)];
        Random.Shared.Shuffle(ports);
        foreach (int port in ports)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
                socket.Bind(new IPEndPoint(address, port));
                socket.Listen(16);
                problem = null;
                return socket;
            }
            catch (SocketException e)
            {
                socket?.Dispose();
                if (e.SocketErrorCode != SocketError.AddressNotAvailable) continue; // the port is taken, or Windows keeps it for something
                problem = "This PC is no longer on that network.";
                return null;
            }
        }
        problem = "Other programs use all the ports RShare can listen on. Close some, or restart the PC.";
        return null;
    }

    /// <summary>Takes back the code: a new one, for another phone. The one that used it is told, and what it was doing ends.</summary>
    public void NewCode()
    {
        Session old;
        lock (_gate)
        {
            if (_session is null) return;
            old = _session;
            _session = new Session((IPEndPoint)_listener!.LocalEndPoint!);
            _said = null;
            _lastUse = Environment.TickCount64;
        }
        _ = Task.Run(() => End(old, "code"));
    }

    /// <summary>
    /// Stops: nothing listens any more, what goes on is cut, and half-sent files are gone. Waits for that, a moment as a
    /// rule and never more than some seconds.
    /// </summary>
    public void Stop() => Stop(null, null);

    void Stop(string? why, Socket? only)
    {
        Socket? listener;
        Session? session;
        lock (_gate)
        {
            if (only is not null && _listener != only) return; // another has started meanwhile
            (listener, session) = (_listener, _session);
            (_listener, _session, _said) = (null, null, why);
        }
        listener?.Dispose();
        if (session is not null) End(session, "closed");
    }

    /// <summary>Ends a code. A phone waiting for news of the list gets that as its answer; everything else is cut.</summary>
    void End(Session session, string why)
    {
        Task[] running;
        lock (_gate)
        {
            session.Over = why;
            foreach (var transfer in session.Transfers) transfer.Cut();
            ListChanged();
            running = [.. session.Running];
        }
        Task.WaitAll(running, TimeSpan.FromMilliseconds(400));
        session.Stop.Cancel();
        Task.WaitAll(running, TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }

    async Task StopWhenIdleAsync(Socket listener)
    {
        while (true)
        {
            await Task.Delay(_limits.Idle / 30);
            lock (_gate)
            {
                if (_listener != listener) return;
                if (_session!.Transfers.Count > 0) _lastUse = Environment.TickCount64;
                if (Environment.TickCount64 - _lastUse < _limits.Idle.TotalMilliseconds) continue;
            }
            Stop(string.Create(CultureInfo.InvariantCulture, $"Stopped: no phone used it for {_limits.Idle.TotalMinutes:0} minutes. Press New code to start again."), listener);
            return;
        }
    }

    // ---- connections ---------------------------------------------------------------------------------------

    async Task AcceptAsync(Socket listener)
    {
        while (true)
        {
            Socket socket;
            try { socket = await listener.AcceptAsync(); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException e) // stopped, or this caller has left already
            {
                lock (_gate)
                    if (_listener != listener) return;
                if (e.SocketErrorCode != SocketError.ConnectionReset) await Task.Delay(100);
                continue;
            }
            bool served;
            try { served = TryServe(listener, socket); }
            catch (Exception) { served = false; } // one caller's trouble, never the others'
            if (!served) socket.Close(0); // not a word, and nothing kept of it
        }
    }

    bool TryServe(Socket listener, Socket socket)
    {
        lock (_gate)
        {
            if (_listener != listener || _session is not { } session) return false;
            if (socket.RemoteEndPoint is not IPEndPoint { Address: var caller } || !Admits(session, caller)) return false;
            session.Connections[caller] = session.Connections.GetValueOrDefault(caller) + 1;
            var serving = Task.Run(() => ServeAsync(socket, caller, session));
            session.Running.Add(serving);
            serving.ContinueWith(_ =>
            {
                lock (_gate)
                {
                    session.Running.Remove(serving);
                    if (--session.Connections[caller] == 0) session.Connections.Remove(caller);
                }
            }, TaskScheduler.Default);
            return true;
        }
    }

    /// <summary>
    /// Whether a caller is let in at all: one from a private network, that hasn't tried too many wrong codes, while there
    /// is room. What others take up never keeps the phone out.
    /// </summary>
    bool Admits(Session session, IPAddress caller)
    {
        if (!PhoneNetwork.IsPrivate(caller) && !(session.Loopback && IPAddress.IsLoopback(caller))) return false;
        int all = session.Connections.Values.Sum(), own = session.Connections.GetValueOrDefault(caller);
        if (all >= _limits.Connections) return false;
        if (caller.Equals(session.Phone)) return true;
        int phones = session.Phone is { } phone ? session.Connections.GetValueOrDefault(phone) : 0;
        if (own >= _limits.PerStranger || all - phones >= _limits.Strangers) return false;
        return session.WrongTries.TryGetValue(caller, out int tries) ? tries < _limits.WrongTries : session.WrongTries.Count < MaxCallersWatched;
    }

    const int MaxCallersWatched = 256;

    async Task ServeAsync(Socket socket, IPAddress caller, Session session)
    {
        try
        {
            using var connection = new PhoneConnection(socket, caller, _limits, session.Stop.Token);
            int refusal = await connection.ReadRequestAsync();
            if (refusal < 0) return;
            if (refusal > 0) await connection.AnswerAsync(refusal);
            else await RouteAsync(connection, session);
            await connection.FinishAsync(PhoneConnection.MaxOtherBody, TimeSpan.FromSeconds(1));
        }
        catch (Exception) { } // gone, too slow, cut, or something nobody thought of: it ends this connection, never the server
    }

    async Task RouteAsync(PhoneConnection connection, Session session)
    {
        var request = connection.Request!;
        // Our own address is part of it: a page elsewhere whose name was made to lead here comes with that name.
        if (request["Host"] != session.Host || !IsCode(request.Code, session.Code))
        {
            CountWrongTry(session, connection.Caller);
            await connection.AnswerAsync(404);
            return;
        }
        if (request["Origin"] is { } origin && origin != session.Origin) // sent by another site's page
        {
            await connection.AnswerAsync(403);
            return;
        }
        if (!TryOwn(session, connection.Caller, request["User-Agent"]))
        {
            string nonce = NewNonce();
            await connection.AnswerAsync(403, Html, Encoding.UTF8.GetBytes(PhonePage.InUse(nonce)), PolicyHeader(nonce));
            return;
        }
        if (request.Method is not "POST" and not "GET" and not "HEAD" || request.Method == "POST" != (request.Rest == "/send"))
        {
            await connection.AnswerAsync(405, more: request.Rest == "/send" ? "Allow: POST\r\n" : "Allow: GET, HEAD\r\n");
            return;
        }
        if (request.Method != "POST" && request.ContentLength > PhoneConnection.MaxOtherBody)
        {
            await connection.AnswerAsync(413);
            return;
        }
        switch (request.Rest)
        {
            case "":
                await connection.AnswerAsync(308, more: $"Location: /{session.Code}/\r\n"); // typed without the last slash
                return;
            case "/":
                string nonce = NewNonce();
                await connection.AnswerAsync(200, Html, Encoding.UTF8.GetBytes(PhonePage.Transfer(nonce, _computer)), PolicyHeader(nonce));
                return;
            case "/list":
                await AnswerListAsync(connection, session);
                return;
            case "/send":
                await ReceiveAsync(connection, session);
                return;
        }
        PhoneOffer? offer = null;
        bool open = request.Rest.StartsWith("/open/", StringComparison.Ordinal);
        if (open || request.Rest.StartsWith("/save/", StringComparison.Ordinal))
            lock (_gate) offer = Array.Find(_offers, o => o.Id == request.Rest["/save/".Length..]);
        string? type = offer is null ? null : !open ? Bytes : offer.IsFolder ? null : OpensAs(offer.Name);
        if (offer is null || type is null) await connection.AnswerAsync(404);
        else if (offer.IsFolder) await SendFolderAsync(connection, session, offer);
        else await SendFileAsync(connection, session, offer, type, open);
    }

    /// <summary>Compared in the same time however much of it is right, so that the time says nothing about the code.</summary>
    static bool IsCode(string given, string code) => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(code));

    /// <summary>Not the phone's own: its browser asks by itself for a site's icon, which no code leads to.</summary>
    void CountWrongTry(Session session, IPAddress caller)
    {
        lock (_gate)
            if (!caller.Equals(session.Phone) && (session.WrongTries.ContainsKey(caller) || session.WrongTries.Count < MaxCallersWatched))
                session.WrongTries[caller] = session.WrongTries.GetValueOrDefault(caller) + 1;
    }

    /// <summary>Whether the code is this caller's: the first one's to use it, and nobody else's after that.</summary>
    bool TryOwn(Session session, IPAddress caller, string? userAgent)
    {
        lock (_gate)
        {
            if (session.Phone is null) (session.Phone, session.Device) = (caller, PhoneStatus.Device(userAgent));
            if (!caller.Equals(session.Phone)) return false;
            if (session == _session) _lastUse = Environment.TickCount64;
            return true;
        }
    }

    static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

    static string PolicyHeader(string nonce) => $"Content-Security-Policy: {PhonePage.Policy(nonce)}\r\n";

    // ---- what is offered -----------------------------------------------------------------------------------

    /// <summary>Whether a file or folder can be sent, going by its path: it is on a disk, and not a whole drive (which has no name).</summary>
    public static bool CanOffer(string path) => Path.IsPathFullyQualified(path) && NameOf(path).Length > 0;

    static string NameOf(string path) => Path.GetFileName(path.TrimEnd('\\', '/'));

    /// <summary>
    /// Puts files and folders on the phone's list; what is on it already stays as it is. With more than the list has room
    /// for it takes none: the first of them would look as if all were on their way. Returns a sentence about what couldn't
    /// be added, or null. Asks the disk about each: not for the window's thread.
    /// </summary>
    public string? Offer(IReadOnlyCollection<string> paths)
    {
        lock (_gate)
        {
            int more = paths.Where(CanOffer).Distinct(StringComparer.OrdinalIgnoreCase)
                .Count(path => !Array.Exists(_offers, o => o.Path.Equals(path, StringComparison.OrdinalIgnoreCase)));
            if (_offers.Length + more > MaxOffers)
                return $"Nothing was added: the list holds {MaxOffers} files and folders at most. To send more at once, put them in a folder and add that.";
        }
        int refused = 0;
        bool full = false;
        foreach (string path in paths)
        {
            if (!CanOffer(path) || Look(new PhoneOffer(NewId(), path, PhoneNames.ForShowing(NameOf(path)), Directory.Exists(path), -1)) is not { Gone: false } offer)
            {
                refused++;
                continue;
            }
            lock (_gate)
            {
                if (Array.Exists(_offers, o => o.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                full = _offers.Length >= MaxOffers;
                if (full) break;
                _offers = [.. _offers, offer];
                ListChanged();
            }
        }
        if (full) return $"The list is full: it holds {MaxOffers} files and folders."; // more were added meanwhile
        return refused == 0 ? null : (refused == 1 ? "1 item wasn't added" : $"{refused} items weren't added") + ": only files and folders on a disk can be sent, and not a whole drive.";
    }

    static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>Takes files off the list; one on its way to the phone stops.</summary>
    public void Withdraw(IReadOnlyCollection<string> ids)
    {
        lock (_gate)
        {
            if (!Array.Exists(_offers, o => ids.Contains(o.Id))) return;
            _offers = Array.FindAll(_offers, o => !ids.Contains(o.Id));
            ListChanged();
            if (_session is null) return;
            foreach (var transfer in _session.Transfers)
                if (transfer.Offer is { } offer && ids.Contains(offer)) transfer.Cut();
        }
    }

    /// <summary>Answers a phone that waits for news of the list. Under _gate.</summary>
    void ListChanged()
    {
        _version++;
        _changed.TrySetResult();
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>An offer as its file is now.</summary>
    static PhoneOffer Look(PhoneOffer offer)
    {
        if (!Native.TryGetMetadata(offer.Path, out var attributes, out long size, out _, out _)) return offer with { Gone = true };
        return offer with { Gone = attributes.HasFlag(FileAttributes.Directory) != offer.IsFolder, Size = size };
    }

    /// <summary>
    /// Sees whether the files on the list are still there and as they were, and how much room there is for the phone's.
    /// Every few seconds at most, and the phone doesn't wait for it: a folder on the network can take long to answer.
    /// </summary>
    void LookAgain()
    {
        PhoneOffer[] offers;
        string folder;
        lock (_gate)
        {
            if (_looking || Environment.TickCount64 - _looked < _limits.Look.TotalMilliseconds) return;
            _looking = true;
            (offers, folder) = (_offers, _folder);
        }
        _ = Task.Run(() =>
        {
            var now = offers.Select(Look).ToDictionary(o => o.Id);
            long free = ContentNative.DiskSpace(folder).Free;
            lock (_gate)
            {
                (_looking, _looked) = (false, Environment.TickCount64);
                if (folder == _folder) _room = free < 0 ? -1 : Math.Max(0, free - _limits.SpareRoom);
                PhoneOffer[] looked = [.. _offers.Select(o => now.TryGetValue(o.Id, out var n) ? n with { Sent = o.Sent } : o)];
                if (looked.AsSpan().SequenceEqual(_offers)) return;
                _offers = looked;
                ListChanged();
            }
        });
    }

    /// <summary>The list, at once when the phone's copy of it is old, otherwise as soon as it changes or a few seconds have passed.</summary>
    async Task AnswerListAsync(PhoneConnection connection, Session session)
    {
        LookAgain();
        Task? change = null;
        lock (_gate)
            if (session.Over is null && connection.Request!.Query == "v=" + _version) change = _changed.Task;
        if (change is not null) await Task.WhenAny(change, Task.Delay(_limits.Hold, connection.Token));
        var list = new ArrayBufferWriter<byte>();
        lock (_gate) WriteList(list, session);
        await connection.AnswerAsync(200, "application/json", list.WrittenSpan.ToArray());
    }

    void WriteList(ArrayBufferWriter<byte> to, Session session)
    {
        using var json = new Utf8JsonWriter(to);
        json.WriteStartObject();
        json.WriteString("version", _version.ToString(CultureInfo.InvariantCulture));
        json.WriteString("over", session.Over);
        if (_room < 0) json.WriteNull("room");
        else json.WriteNumber("room", _room);
        json.WriteStartArray("files");
        foreach (var offer in _offers)
        {
            json.WriteStartObject();
            json.WriteString("id", offer.Id);
            json.WriteString("name", offer.Name);
            json.WriteNumber("size", offer.Size);
            json.WriteBoolean("folder", offer.IsFolder);
            json.WriteBoolean("open", !offer.IsFolder && OpensAs(offer.Name) is not null);
            json.WriteBoolean("gone", offer.Gone);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    // ---- to the phone --------------------------------------------------------------------------------------

    /// <summary>
    /// What the phone's browser may show itself: pictures and videos, so that they can be kept with its photos. Never HTML,
    /// SVG or XML, which could run a script as if it were our own page's.
    /// </summary>
    static string? OpensAs(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".heic" => "image/heic",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        _ => null,
    };

    async Task SendFileAsync(PhoneConnection connection, Session session, PhoneOffer offer, string type, bool open)
    {
        SafeFileHandle file;
        long length;
        DateTime modified;
        try
        {
            // Others can go on writing, renaming and deleting it.
            file = File.OpenHandle(Native.LongPath(offer.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan);
            try { (length, modified) = (RandomAccess.GetLength(file), Modified(file).ToUniversalTime()); }
            catch { file.Dispose(); throw; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            bool gone = e is FileNotFoundException or DirectoryNotFoundException;
            await connection.AnswerAsync(gone ? 404 : 503, gone ? "This file is no longer on the PC." : "The PC couldn't read this file. Another program may be using it.");
            return;
        }
        using (file)
        {
            var request = connection.Request!;
            // A part is only good for the file it was begun with.
            string tag = string.Create(CultureInfo.InvariantCulture, $"\"{length:x}-{modified.Ticks:x}\"");
            string? range = request["If-Range"] is { } same && same != tag ? null : request["Range"];
            var (status, start, count) = PhoneRange.Read(range, length);
            if (status == 416)
            {
                await connection.AnswerAsync(416, more: string.Create(CultureInfo.InvariantCulture, $"Content-Range: bytes */{length}\r\n"));
                return;
            }
            string more = $"Accept-Ranges: bytes\r\nETag: {tag}\r\nLast-Modified: {modified:R}\r\nContent-Disposition: {PhoneNames.Disposition(offer.Name, open)}\r\n"
                + (status == 206 ? string.Create(CultureInfo.InvariantCulture, $"Content-Range: bytes {start}-{start + count - 1}/{length}\r\n") : "");
            if (request.Method == "HEAD")
            {
                await connection.BeginAnswerAsync(status, type, count, more);
                return;
            }
            var transfer = Begin(connection, session, offer.Id, offer.Name, length);
            string? said = open || status == 206 ? null : offer.Name + " wasn't sent to its end"; // a video is left off where one stops looking
            bool whole = false;
            try
            {
                long at = start, end = start + count;
                transfer.Done = at;
                await connection.BeginAnswerAsync(status, type, count, more);
                var buffer = new byte[(int)Math.Min(BufferSize, Math.Max(count, 1))];
                while (at < end)
                {
                    int n = await RandomAccess.ReadAsync(file, buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - at)), at, connection.Token);
                    if (n == 0) return; // shorter than it was: the phone sees that it broke off
                    await connection.SendAsync(buffer.AsMemory(0, n));
                    transfer.Done = at += n;
                }
                whole = await connection.FinishAsync(PhoneConnection.MaxOtherBody, _limits.Answer) && HasArrived(session, offer.Id, tag, start, end, length);
                if (whole) said = PhoneStatus.Sent(offer.Name, []);
            }
            finally { Finish(session, transfer, said, whole); }
        }
    }

    /// <summary>When a file was last changed, by this PC's clock. Some carry a date that can't be: 1980 then, where a .zip's dates begin.</summary>
    internal static DateTime Modified(SafeFileHandle file)
    {
        try { return File.GetLastWriteTime(file); }
        catch (ArgumentOutOfRangeException) { return new DateTime(1980, 1, 1); }
    }

    /// <summary>Notes a part the phone has taken; true once it has the whole file. A phone fetches a large one in many parts, some side by side.</summary>
    bool HasArrived(Session session, string offer, string tag, long start, long end, long length)
    {
        lock (_gate)
        {
            if (!session.Arrived.TryGetValue(offer, out var had) || had.Tag != tag) session.Arrived[offer] = had = (tag, []);
            PhoneRange.Join(had.Parts, start, end);
            if (had.Parts is not [(0, var to)] || to != length) return false;
            session.Arrived.Remove(offer); // saved again, it is counted again
            return true;
        }
    }

    async Task SendFolderAsync(PhoneConnection connection, Session session, PhoneOffer offer)
    {
        if (!Directory.Exists(offer.Path))
        {
            await connection.AnswerAsync(404, "This folder is no longer on the PC.");
            return;
        }
        string name = offer.Name + ".zip", more = $"Content-Disposition: {PhoneNames.Disposition(name, open: false)}\r\n";
        if (connection.Request!.Method == "HEAD")
        {
            await connection.BeginAnswerAsync(200, Bytes, null, more);
            return;
        }
        var transfer = Begin(connection, session, offer.Id, name, -1);
        string said = name + " wasn't sent to its end";
        bool whole = false;
        try
        {
            await connection.BeginAnswerAsync(200, Bytes, null, more);
            var zip = new PhoneZip(async data =>
            {
                await connection.SendChunkAsync(data);
                transfer.Done += data.Length;
            });
            await zip.WriteAsync(offer.Path, offer.Name, connection.Token);
            await connection.SendChunkAsync(default);
            whole = await connection.FinishAsync(PhoneConnection.MaxOtherBody, _limits.Answer);
            if (whole) said = PhoneStatus.Sent(name, zip.LeftOut);
        }
        catch (IOException e) { said = $"{name} wasn't sent: a file in it couldn't be read to its end ({e.Message.TrimEnd('.')})"; }
        finally { Finish(session, transfer, said, whole); }
    }

    // ---- from the phone ------------------------------------------------------------------------------------

    async Task ReceiveAsync(PhoneConnection connection, Session session)
    {
        var request = connection.Request!;
        if (PhoneNames.FromHeader(request["X-File-Name"]) is not { } sent)
        {
            await connection.AnswerAsync(400, "The file's name couldn't be read.");
            return;
        }
        if (request.ContentLength is not { } length)
        {
            await connection.AnswerAsync(411);
            return;
        }
        string folder = Folder, name = PhoneNames.ForSaving(sent, PhoneUpload.LongestName(folder));
        var transfer = Begin(connection, session, null, name, length);
        string said = name + " didn't arrive";
        string? path = null;
        bool noRoom = false;
        try
        {
            noRoom = ContentNative.DiskSpace(folder).Free is >= 0 and var free && length > free - _limits.SpareRoom;
            if (!noRoom)
            {
                using var upload = PhoneUpload.Create(folder, length);
                var buffer = new byte[(int)Math.Min(BufferSize, Math.Max(length, 1))];
                for (int n; (n = await connection.ReadBodyAsync(buffer)) > 0; transfer.Done += n)
                    await upload.WriteAsync(buffer.AsMemory(0, n), connection.Token);
                path = upload.Save(name, ModifiedOnPhone(request["X-File-Modified"]));
                said = "Got " + Path.GetFileName(path);
                lock (_gate) _arrivals = [new PhoneArrival(path, length), .. _arrivals];
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            noRoom = PhoneUpload.IsNoRoom(e);
            said = $"{name} wasn't saved: {e.Message.TrimEnd('.')}";
        }
        finally
        {
            if (noRoom) said = $"{name} wasn't saved: there isn't enough room for it";
            Finish(session, transfer, said, whole: path is not null);
        }
        if (path is null)
        {
            await connection.AnswerAsync(noRoom ? 507 : 500, noRoom ? "There isn't enough room on the PC for this file."
                : "The PC couldn't save this file. Choose another folder on the PC, then try again.");
            // Takes some of what is still coming: only then does the phone read the answer.
            await connection.FinishAsync(64 * 1024 * 1024, TimeSpan.FromSeconds(5));
            return;
        }
        var answer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(answer))
        {
            json.WriteStartObject();
            json.WriteString("name", Path.GetFileName(path));
            json.WriteEndObject();
        }
        await connection.AnswerAsync(200, "application/json", answer.WrittenSpan.ToArray());
    }

    /// <summary>The date a file had on the phone (milliseconds since 1970), when it is one that can be.</summary>
    static DateTime? ModifiedOnPhone(string? value)
    {
        if (value is null or { Length: > 15 } || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long milliseconds)) return null;
        var date = DateTime.UnixEpoch.AddMilliseconds(milliseconds);
        return date.Year >= 1980 && date <= DateTime.UtcNow.AddDays(1) ? date : null;
    }

    PhoneTransfer Begin(PhoneConnection connection, Session session, string? offer, string name, long total)
    {
        var transfer = new PhoneTransfer(connection.Cut, offer, name, total);
        lock (_gate)
        {
            session.Transfers.Add(transfer);
            if (session.Over is not null) transfer.Cut(); // it ended while this one was being got ready
        }
        return transfer;
    }

    /// <summary>A file's way has ended: <paramref name="whole"/> when all of it is where it was to go. <paramref name="said"/> is the line that says so, if any.</summary>
    void Finish(Session session, PhoneTransfer transfer, string? said, bool whole)
    {
        lock (_gate)
        {
            session.Transfers.Remove(transfer);
            if (whole) _offers = [.. _offers.Select(o => o.Id == transfer.Offer ? o with { Sent = true } : o)]; // no news for the phone
            if (session != _session) return;
            _said = said ?? _said;
            _lastUse = Environment.TickCount64;
        }
    }
}
