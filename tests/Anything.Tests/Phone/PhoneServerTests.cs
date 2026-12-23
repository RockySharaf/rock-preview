using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Anything.Core;
using Anything.Core.Phone;

namespace Anything.Tests.Phone;

/// <summary>
/// The phone's server spoken to over real connections, byte for byte: what a phone does with it, and what somebody else on
/// the network could try. It listens on this PC's own loopback address; callers from 127.0.0.2 and on are other phones.
/// </summary>
public sealed class PhoneServerTests : IDisposable
{
    const string Phone = "127.0.0.1", Other = "127.0.0.2";

    readonly string _root = Path.Combine(AppContext.BaseDirectory, "phone-" + Guid.NewGuid().ToString("N"));
    readonly string _folder, _shared;
    readonly List<PhoneServer> _servers = [];

    public PhoneServerTests()
    {
        _folder = Directory.CreateDirectory(Path.Combine(_root, "from the phone")).FullName;
        _shared = Directory.CreateDirectory(Path.Combine(_root, "to the phone")).FullName;
    }

    public void Dispose()
    {
        foreach (var server in _servers) server.Dispose();
        DeleteFolder(_root);
    }

    /// <summary>
    /// Another program (a virus scan, Rock Preview itself) can have a new file open for a moment, so it is tried for a
    /// while. A file the server left open still fails the test.
    /// </summary>
    internal static void DeleteFolder(string folder)
        => FileRetry.Run(() => { if (Directory.Exists(folder)) Directory.Delete(folder, true); }, attempts: 50, () => Thread.Sleep(100));

    static readonly PhoneLimits Limits = new() { AllowAdministrator = true, SpareRoom = 0, Hold = TimeSpan.FromMilliseconds(50), Look = TimeSpan.FromMilliseconds(100) };

    PhoneServer Serve(PhoneLimits? limits = null)
    {
        var server = new PhoneServer("Anna's <PC>", _folder, limits ?? Limits);
        _servers.Add(server);
        Assert.Null(server.Start(IPAddress.Loopback));
        return server;
    }

    string Share(string name, byte[] bytes)
    {
        string path = Path.Combine(_shared, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Offers one file and says where the phone gets it: "save/..." with its id.</summary>
    static string Offer(PhoneServer server, string path, string how = "save")
    {
        Assert.Null(server.Offer([path]));
        return $"{how}/{server.View().Offers[^1].Id}";
    }

    // ---- a phone, in bytes ----

    sealed record Answer(int Status, Dictionary<string, string> Headers, byte[] Body)
    {
        public string Text => Encoding.UTF8.GetString(Body);
        public string? this[string name] => Headers.GetValueOrDefault(name);
    }

    static string Host(PhoneServer server) => new Uri(server.View().Url!).Authority;
    static string Code(PhoneServer server) => new Uri(server.View().Url!).AbsolutePath; // "/<code>/"

    static string Get(PhoneServer server, string path, string more = "", string method = "GET")
        => $"{method} {(path.StartsWith('/') ? path : Code(server) + path)} HTTP/1.1\r\nHost: {Host(server)}\r\n{more}\r\n";

    static string Send(PhoneServer server, string name, long length, string more = "")
        => Get(server, "send", $"X-File-Name: {name}\r\nContent-Length: {length}\r\n{more}", "POST");

    static async Task<Socket> ConnectAsync(PhoneServer server, string from = Phone)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendTimeout = 10_000 };
        socket.Bind(new IPEndPoint(IPAddress.Parse(from), 0));
        await socket.ConnectAsync(IPAddress.Loopback, new Uri(server.View().Url!).Port);
        return socket;
    }

    /// <summary>The whole answer; null when the connection ended without one.</summary>
    static async Task<Answer?> AskAsync(PhoneServer server, string request, byte[]? body = null, string from = Phone)
    {
        using var socket = await ConnectAsync(server, from);
        try { await socket.SendAsync((byte[])[.. Encoding.Latin1.GetBytes(request), .. body ?? []]); }
        catch (SocketException) { } // refused before all of it was sent
        return await ReadAsync(socket);
    }

    static async Task<Answer?> ReadAsync(Socket socket)
    {
        var all = new MemoryStream();
        var buffer = new byte[64 * 1024];
        using var enough = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            for (int n; (n = await socket.ReceiveAsync(buffer, SocketFlags.None, enough.Token)) > 0;) all.Write(buffer, 0, n);
        }
        catch (SocketException) { }
        byte[] bytes = all.ToArray();
        int end = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
        if (end < 0) return null;
        string[] lines = Encoding.ASCII.GetString(bytes, 0, end).Split("\r\n");
        var headers = lines.Skip(1).Select(l => l.Split(": ", 2)).ToDictionary(l => l[0], l => l[1], StringComparer.OrdinalIgnoreCase);
        byte[] rest = bytes[(end + 4)..];
        return new Answer(int.Parse(lines[0].Split(' ')[1]), headers, headers.ContainsKey("Transfer-Encoding") && rest.Length > 0 ? Joined(rest) : rest);
    }

    /// <summary>An answer in chunks, put together; it must end properly.</summary>
    static byte[] Joined(byte[] chunks)
    {
        var to = new MemoryStream();
        for (int at = 0; ;)
        {
            int line = chunks.AsSpan(at).IndexOf("\r\n"u8);
            int size = Convert.ToInt32(Encoding.ASCII.GetString(chunks, at, line), 16);
            at += line + 2;
            to.Write(chunks, at, size);
            at += size;
            Assert.Equal("\r\n"u8.ToArray(), chunks[at..(at + 2)]);
            at += 2;
            if (size > 0) continue;
            Assert.Equal(chunks.Length, at);
            return to.ToArray();
        }
    }

    static async Task<JsonElement> ListAsync(PhoneServer server, string version = "")
    {
        var answer = await AskAsync(server, Get(server, "list?v=" + version));
        Assert.Equal((200, "application/json"), (answer!.Status, answer["Content-Type"]));
        return JsonDocument.Parse(answer.Body).RootElement;
    }

    static async Task UntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "It never came to that.");
            await Task.Delay(10);
        }
    }

    /// <summary>Everything in the folder, hidden files too.</summary>
    string[] Received() => [.. new DirectoryInfo(_folder).GetFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }).Select(f => f.Name).Order(StringComparer.Ordinal)];

    // ---- the code, and whose it is ----

    [Theory]
    [InlineData(@"C:\Photos\beach.jpg", true)]
    [InlineData(@"C:\Photos\", true)]
    [InlineData(@"\\server\share\report.pdf", true)]
    [InlineData(@"C:\", false)] // a whole drive
    [InlineData("C:", false)]
    [InlineData("beach.jpg", false)]
    [InlineData("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", false)] // This PC
    [InlineData("", false)]
    public void RShareIsOfferedForWhatIsOnADisk(string path, bool offered) => Assert.Equal(offered, PhoneServer.CanOffer(path));

    [Fact]
    public async Task ThePageComesWithTheCodeAndTakesNothingFromElsewhere()
    {
        var server = Serve();
        Assert.Matches(@"^http://127\.0\.0\.1:487[01]\d/[0-9a-f]{32}/$", server.View().Url);
        Assert.Equal((PhoneStatus.Waiting, false), (server.View().State, server.View().Connected));

        var page = await AskAsync(server, Get(server, "", "User-Agent: Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X)\r\n"));
        Assert.Equal((200, "text/html; charset=utf-8"), (page!.Status, page["Content-Type"]));
        Assert.Equal(("no-store", "nosniff", "no-referrer", "close"), (page["Cache-Control"], page["X-Content-Type-Options"], page["Referrer-Policy"], page["Connection"]));
        Assert.Equal(("Connected: iPhone", true), (server.View().State, server.View().Connected));

        string nonce = Regex.Match(page["Content-Security-Policy"]!, @"script-src 'nonce-([^']+)'").Groups[1].Value;
        Assert.Equal(16, Convert.FromBase64String(nonce).Length);
        Assert.Equal($"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; connect-src 'self'; img-src 'self'; form-action 'none'; frame-ancestors 'none'; base-uri 'none'",
            page["Content-Security-Policy"]);
        Assert.Contains($"<script nonce=\"{nonce}\">", page.Text);
        Assert.Contains($"<style nonce=\"{nonce}\">", page.Text);
        Assert.Contains("<h1>Anna&#39;s &lt;PC&gt;</h1>", page.Text);
        Assert.DoesNotContain("%PC%", page.Text);
        Assert.DoesNotMatch(@"(?i)https?:|//[a-z]|<link|@import|url\(|\son\w+=|\sstyle=|innerHTML|eval\(", page.Text.Replace("<!doctype html>", ""));
        Assert.NotEqual(nonce, Regex.Match((await AskAsync(server, Get(server, "")))!["Content-Security-Policy"]!, @"'nonce-([^']+)'").Groups[1].Value);

        // Typed by hand without its last slash.
        var redirect = await AskAsync(server, Get(server, Code(server).TrimEnd('/')));
        Assert.Equal((308, Code(server)), (redirect!.Status, redirect["Location"]));
        // Only the head is asked for.
        var head = await AskAsync(server, Get(server, "", method: "HEAD"));
        Assert.Equal((200, 0), (head!.Status, head.Body.Length));
        Assert.True(int.Parse(head["Content-Length"]!) > 1000);
    }

    [Fact]
    public async Task WithoutTheCodeTheAnswerSaysNothing()
    {
        var server = Serve();
        string code = Code(server).Trim('/');
        string changed = (code[0] == '0' ? '1' : '0') + code[1..];
        foreach (string path in new[] { "/", "/favicon.ico", "/" + changed + "/", "/" + code[..31] + "/", "/" + code + "0/", "/" + code.ToUpperInvariant() + "0/", "//" + code + "/", "/x/" + code + "/", "/?" + code, "/" + changed + "/list", "/%" + code[1..] + "/" })
        {
            var answer = await AskAsync(server, Get(server, path), from: Other);
            Assert.Equal((404, "Not Found"), (answer!.Status, answer.Text));
            string all = string.Join("\n", answer.Headers.Select(h => h.Key + ": " + h.Value));
            Assert.DoesNotMatch("(?i)rock|phone|preview|server|" + code, all);
            Assert.False(server.View().Connected);
        }
        // Even a file to save: it isn't taken, and nobody owns the code for it.
        var sent = await AskAsync(server, Get(server, "/" + changed + "/send", "X-File-Name: a.txt\r\nContent-Length: 5\r\n", "POST"), "hello"u8.ToArray(), Other);
        Assert.Equal(404, sent!.Status);
        Assert.Empty(Received());
        Assert.False(server.View().Connected);
    }

    [Fact]
    public async Task AfterTwentyWrongTriesACallerIsIgnored()
    {
        var server = Serve();
        for (int i = 0; i < 20; i++) Assert.Equal(404, (await AskAsync(server, Get(server, "/" + i.ToString("x32") + "/"), from: Other))!.Status);
        Assert.Null(await AskAsync(server, Get(server, "/" + 21.ToString("x32") + "/"), from: Other));
        Assert.Null(await AskAsync(server, Get(server, ""), from: Other)); // not even with the code
        Assert.Equal(200, (await AskAsync(server, Get(server, "")))!.Status); // others are

        // The phone's own browser asks for things by itself, however often: they don't count.
        for (int i = 0; i < 25; i++) Assert.Equal(404, (await AskAsync(server, Get(server, "/apple-touch-icon.png")))!.Status);
        Assert.Equal(200, (await AskAsync(server, Get(server, "")))!.Status);

        server.NewCode();
        Assert.Equal(200, (await AskAsync(server, Get(server, ""), from: Other))!.Status);
    }

    [Fact]
    public async Task TheFirstPhoneOwnsTheCodeUntilThereIsANewOne()
    {
        var server = Serve();
        string save = Offer(server, Share("a.txt", "a"u8.ToArray()));
        Assert.Equal(200, (await AskAsync(server, Get(server, "")))!.Status);
        foreach (string request in new[] { Get(server, ""), Get(server, "list"), Get(server, save), Send(server, "b.txt", 1) })
        {
            var answer = await AskAsync(server, request, "b"u8.ToArray(), Other);
            Assert.Equal(403, answer!.Status);
            Assert.Contains("This code is already in use", answer.Text);
            Assert.Contains("Press New code on the PC", answer.Text);
            Assert.Contains("default-src 'none'", answer["Content-Security-Policy"]);
        }
        Assert.Empty(Received());

        string old = Code(server);
        server.NewCode();
        Assert.NotEqual(old, Code(server));
        Assert.Equal((PhoneStatus.Waiting, false), (server.View().State, server.View().Connected));
        Assert.Equal(404, (await AskAsync(server, Get(server, old)))!.Status);
        Assert.Equal(200, (await AskAsync(server, Get(server, "list"), from: Other))!.Status); // any request with the code will do
        Assert.Equal(403, (await AskAsync(server, Get(server, "")))!.Status);
        Assert.Single(server.View().Offers); // the list is the PC's, not the phone's
    }

    [Fact]
    public async Task ANewCodeCutsWhatThePhoneWasDoing()
    {
        var server = Serve(Limits with { Hold = TimeSpan.FromSeconds(10) });
        string save = Offer(server, Share("big.bin", new byte[60_000_000]));
        string version = (await ListAsync(server)).GetProperty("version").GetString()!;
        using var saving = await ConnectAsync(server);
        saving.ReceiveBufferSize = 8192; // it takes nothing
        await saving.SendAsync(Encoding.ASCII.GetBytes(Get(server, save)));
        using var sending = await ConnectAsync(server);
        await sending.SendAsync(Encoding.ASCII.GetBytes(Send(server, "half.bin", 1000) + new string('x', 500)));
        var waiting = AskAsync(server, Get(server, "list?v=" + version));
        await UntilAsync(() => server.View().State is "Getting half.bin, 50% (and 1 more)");
        Assert.Single(Received());

        server.NewCode();
        Assert.Equal("code", JsonDocument.Parse((await waiting)!.Body).RootElement.GetProperty("over").GetString()); // it is told
        Assert.Null(await ReadAsync(sending));
        Assert.True((await ReadAsync(saving))!.Body.Length < 60_000_000);
        await UntilAsync(() => Received().Length == 0);
        Assert.Equal(PhoneStatus.Waiting, server.View().State); // the old phone's troubles are no news for the new one
    }

    // ---- what is refused ----

    [Theory]
    [InlineData("Host: {0}", 200)]
    [InlineData("host:{0}", 200)]
    [InlineData("Host: evil.example", 404)] // a name made to lead to this address: DNS rebinding
    [InlineData("Host: evil.example:{1}", 404)]
    [InlineData("Host: 127.0.0.1", 404)]
    [InlineData("Host: localhost:{1}", 404)]
    [InlineData("Host: 127.0.0.1:1", 404)]
    [InlineData("Host: {0}.", 404)]
    [InlineData("Host: {0}\r\nOrigin: http://{0}", 200)]
    [InlineData("Host: {0}\r\nOrigin: https://{0}", 403)]
    [InlineData("Host: {0}\r\nOrigin: http://127.0.0.1", 403)]
    [InlineData("Host: {0}\r\nOrigin: http://evil.example", 403)]
    [InlineData("Host: {0}\r\nOrigin: null", 403)]
    [InlineData("Host: {0}\r\nOrigin:", 403)]
    public async Task OnlyOurOwnPageAtOurOwnAddressIsAnswered(string headers, int status)
    {
        var server = Serve();
        headers = string.Format(headers, Host(server), new Uri(server.View().Url!).Port);
        var answer = await AskAsync(server, $"GET {Code(server)}list HTTP/1.1\r\n{headers}\r\n\r\n");
        Assert.Equal(status, answer!.Status);
        Assert.Equal(status == 200, server.View().Connected); // what is refused doesn't own the code either
        Assert.DoesNotContain(answer.Headers.Keys, k => k.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OnlyGetHeadAndPost()
    {
        var server = Serve();
        foreach (string method in new[] { "PUT", "DELETE", "OPTIONS", "TRACE", "PATCH", "PROPFIND", "get" })
        {
            var answer = await AskAsync(server, Get(server, "", "Origin: http://" + Host(server) + "\r\nAccess-Control-Request-Method: POST\r\n", method));
            Assert.Equal((405, "GET, HEAD"), (answer!.Status, answer["Allow"]));
            Assert.DoesNotContain(answer.Headers.Keys, k => k.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));
        }
        Assert.Equal((405, "GET, HEAD"), (await AskAsync(server, Get(server, "list", "Content-Length: 0\r\n", "POST"))) is { } a ? (a.Status, a["Allow"]) : default);
        Assert.Equal((405, "POST"), (await AskAsync(server, Get(server, "send"))) is { } b ? (b.Status, b["Allow"]) : default);
    }

    [Fact]
    public async Task SmuggledAndBrokenRequestsEndTheirConnectionAndNothingElse()
    {
        var server = Serve();
        string save = Offer(server, Share("a.txt", "a"u8.ToArray()));
        string host = $"Host: {Host(server)}\r\n", post = $"POST {Code(server)}send HTTP/1.1\r\n{host}X-File-Name: a.txt\r\n", inside = Get(server, save);
        foreach (var (request, status) in new (string, int)[]
        {
            (post + "Transfer-Encoding: chunked\r\n\r\n0\r\n\r\n" + inside, 400),
            (post + $"Content-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n" + inside, 400),
            (post + "Content-Length: 5\r\nContent-Length: 6\r\n\r\nhello!", 400),
            (post + "Content-Length: 5, 5\r\n\r\nhello", 400),
            (post + "Content-Length: +5\r\n\r\nhello", 400),
            (post + "Content-Length: 5\nX: y\r\n\r\nhello", 400), // half a line break
            (post + "Content-Length: 5\r\nX: a\0b\r\n\r\nhello", 400),
            ($"GET {Code(server)} HTTP/1.1\n{host.TrimEnd()}\n\n", 400),
            ($"GET {Code(server)} HTTP/1.0\r\n{host}\r\n", 505),
            ($"GET {Code(server)} HTTP/1.1\r\n{host}{string.Concat(Enumerable.Repeat("X: y\r\n", 64))}\r\n", 431),
            ($"GET {Code(server)} HTTP/1.1\r\n{host}X: {new string('y', 17_000)}\r\n\r\n", 431),
            ("\u0016\u0003\u0001\u0002\0\u0001\0\u0001\u00FC\u0003\u0003", 400), // a browser trying https first
            (Get(server, "list", "Content-Length: 65537\r\n"), 413),
        })
        {
            var answer = await AskAsync(server, request);
            Assert.Equal(status, answer!.Status);
            Assert.Equal(Encoding.UTF8.GetByteCount(answer.Text), int.Parse(answer["Content-Length"]!)); // one answer, and no second one behind it
        }
        Assert.Empty(Received());

        // What follows a whole request is never read as another one.
        var one = await AskAsync(server, Get(server, "list", "Content-Length: 3\r\n") + "abc" + inside + inside);
        Assert.Equal(200, one!.Status);
        Assert.Equal(one.Body.Length, int.Parse(one["Content-Length"]!));
        Assert.Equal("a", (await AskAsync(server, inside))!.Text);
    }

    [Fact]
    public async Task WhoIsTooSlowIsCut()
    {
        var server = Serve(Limits with { Head = TimeSpan.FromMilliseconds(400), Body = TimeSpan.FromSeconds(1) });
        var watch = Stopwatch.StartNew();
        using var silent = await ConnectAsync(server);
        using var dripping = await ConnectAsync(server);
        var drip = Task.Run(async () =>
        {
            try { foreach (char c in Get(server, "") + "never gets this far") { await dripping.SendAsync(new[] { (byte)c }); await Task.Delay(40); } }
            catch (SocketException) { }
        });
        Assert.Null(await ReadAsync(silent));
        Assert.Null(await ReadAsync(dripping)); // it is the whole head that has to be there in time
        Assert.InRange(watch.ElapsedMilliseconds, 300, 5000);
        await drip;

        using var stalled = await ConnectAsync(server);
        await stalled.SendAsync(Encoding.ASCII.GetBytes(Send(server, "a.bin", 100) + "half"));
        await UntilAsync(() => server.View().State == "Getting a.bin, 4%");
        Assert.Null(await ReadAsync(stalled));
        await UntilAsync(() => server.View().State == "a.bin didn't arrive");
        Assert.Empty(Received());

        // Slow is fine, as long as something comes: longer than that altogether.
        using var slow = await ConnectAsync(server);
        await slow.SendAsync(Encoding.ASCII.GetBytes(Send(server, "b.bin", 5)));
        foreach (char c in "hello") { await Task.Delay(250); await slow.SendAsync(new[] { (byte)c }); }
        Assert.Equal(200, (await ReadAsync(slow))!.Status);
    }

    [Fact]
    public async Task WhoLeavesAtOnceIsNoTrouble()
    {
        var server = Serve();
        for (int i = 0; i < 100; i++)
        {
            var socket = await ConnectAsync(server, "127.0.0." + (2 + i % 50));
            try { if (i % 3 == 0) await socket.SendAsync("GET /"u8.ToArray()); }
            catch (SocketException) { } // for a moment there were too many at once, and the server let this one go first
            if (i % 2 == 0) socket.Close(0); // a reset
            else socket.Dispose();
        }
        await UntilAsync(() => AskAsync(server, Get(server, "")).Result?.Status == 200);
    }

    [Fact]
    public async Task OthersCannotKeepThePhoneOut()
    {
        var server = Serve();
        var held = new List<Socket>();
        // A connection that says nothing: is it let in? One that isn't is told at once, but this PC can be busy.
        async Task<bool> Holds(string from, int waitMs = 80)
        {
            var socket = await ConnectAsync(server, from);
            held.Add(socket);
            using var moment = new CancellationTokenSource(waitMs);
            try { await socket.ReceiveAsync(new byte[1], SocketFlags.None, moment.Token); return false; }
            catch (OperationCanceledException) { return true; }
            catch (SocketException) { return false; } // reset
        }
        async Task<bool> IsRefused(string from) => !await Holds(from, waitMs: 5000);
        try
        {
            Assert.Equal(200, (await AskAsync(server, Get(server, "")))!.Status);
            for (int i = 0; i < 4; i++) Assert.True(await Holds("127.0.0.2"));
            Assert.True(await IsRefused("127.0.0.2")); // four each
            for (int i = 0; i < 4; i++) Assert.True(await Holds("127.0.0.3"));
            Assert.True(await IsRefused("127.0.0.4")); // eight together
            Assert.Equal(200, (await AskAsync(server, Get(server, "")))!.Status);
            await Task.Delay(500); // until that one is gone
            for (int i = 0; i < 4; i++) Assert.True(await Holds(Phone));
            Assert.True(await IsRefused(Phone)); // twelve in all
            held[0].Dispose();
            await UntilAsync(() => AskAsync(server, Get(server, "")).Result?.Status == 200);
        }
        finally { foreach (var socket in held) socket.Dispose(); }
    }

    // ---- to the PC ----

    [Fact]
    public async Task AFileFromThePhoneIsSavedAsItWas()
    {
        var server = Serve();
        byte[] bytes = new byte[1_000_001];
        new Random(2).NextBytes(bytes);
        var date = new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        var answer = await AskAsync(server, Send(server, "K%C3%B6ln%20%F0%9F%8F%96.jpg", bytes.Length, $"Origin: http://{Host(server)}\r\nX-File-Modified: {new DateTimeOffset(date).ToUnixTimeMilliseconds()}\r\n"), bytes);
        Assert.Equal((200, "Köln 🏖.jpg"), (answer!.Status, JsonDocument.Parse(answer.Body).RootElement.GetProperty("name").GetString()));

        string path = Path.Combine(_folder, "Köln 🏖.jpg");
        Assert.Equal(["Köln 🏖.jpg"], Received());
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(date, File.GetLastWriteTimeUtc(path));
        Assert.Equal(FileAttributes.Archive, File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.Archive | FileAttributes.ReadOnly));
        Assert.Equal([new PhoneArrival(path, bytes.Length)], server.View().Arrivals);
        Assert.Equal("Got Köln 🏖.jpg", server.View().State);
        if (new DriveInfo(Path.GetPathRoot(_folder)!).DriveFormat == "NTFS")
            Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", File.ReadAllText(path + ":Zone.Identifier"));

        // Nothing at all is a file too; a date that can't be is left out; what comes of one that says little is still one.
        Assert.Equal(200, (await AskAsync(server, Send(server, "empty.txt", 0, "X-File-Modified: 99999999999999\r\n")))!.Status);
        Assert.InRange(File.GetLastWriteTimeUtc(Path.Combine(_folder, "empty.txt")), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
    }

    [Fact]
    public async Task NothingIsEverReplaced()
    {
        var server = Serve();
        File.WriteAllText(Path.Combine(_folder, "photo.jpg"), "mine");
        Directory.CreateDirectory(Path.Combine(_folder, "photo (2).jpg"));
        string[] names = [];
        foreach (string text in new[] { "one", "two" })
        {
            var answer = await AskAsync(server, Send(server, "photo.jpg", 3), Encoding.ASCII.GetBytes(text));
            names = [.. names, JsonDocument.Parse(answer!.Body).RootElement.GetProperty("name").GetString()!];
        }
        Assert.Equal(["photo (3).jpg", "photo (4).jpg"], names);
        Assert.Equal(("mine", "one", "two"), (File.ReadAllText(Path.Combine(_folder, "photo.jpg")), File.ReadAllText(Path.Combine(_folder, "photo (3).jpg")), File.ReadAllText(Path.Combine(_folder, "photo (4).jpg"))));
        Assert.Equal(["photo (4).jpg", "photo (3).jpg"], server.View().Arrivals.Select(a => a.Name)); // the latest first
    }

    [Fact]
    public async Task FilesOfOneNameCanComeSideBySide()
    {
        var server = Serve();
        Assert.Equal(200, (await AskAsync(server, Get(server, "")))!.Status); // the page first, as on a phone: until then a caller gets four connections
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => AskAsync(server, Send(server, "photo.jpg", 100_000), Enumerable.Repeat((byte)i, 100_000).ToArray())));
        Assert.All(answers, a => Assert.Equal(200, a!.Status));
        Assert.Equal(["photo (2).jpg", "photo (3).jpg", "photo (4).jpg", "photo (5).jpg", "photo (6).jpg", "photo.jpg"], Received());
        Assert.Equal([0, 1, 2, 3, 4, 5], Received().Select(name => File.ReadAllBytes(Path.Combine(_folder, name)).Distinct().Single()).Order().Select(b => (int)b));
        Assert.Equal(6, server.View().Arrivals.Count);
    }

    [Theory]
    [InlineData("..%2F..%2Fescaped.txt", "escaped.txt")]
    [InlineData("..%5C..%5Cescaped.txt", "escaped.txt")]
    [InlineData("C%3A%5CWindows%5Cescaped.txt", "escaped.txt")]
    [InlineData("a.txt%3Astream", "a.txt_stream")]
    [InlineData("NUL", "_NUL")]
    [InlineData("com1.txt", "_com1.txt")]
    [InlineData("x%E2%80%AEgpj.exe", "xgpj.exe")]
    [InlineData("a%00b.txt", "ab.txt")]
    [InlineData("a%0D%0Ab.txt", "ab.txt")]
    [InlineData("trailing.txt%20.%20", "trailing.txt")]
    [InlineData("%2E%2E", "file")]
    [InlineData("desktop.ini", "desktop.ini_")]
    public async Task AFileNeverLeavesTheFolder(string sent, string saved)
    {
        var server = Serve();
        var before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories);
        Assert.Equal(200, (await AskAsync(server, Send(server, sent, 5), "hello"u8.ToArray()))!.Status);
        Assert.Equal([saved], Received());
        Assert.Equal([.. before, Path.Combine(_folder, saved)], Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).OrderBy(p => !before.Contains(p) ? 1 : 0));
        Assert.Equal("hello", File.ReadAllText(@"\\?\" + Path.Combine(_folder, saved)));
    }

    [Fact]
    public async Task WhatCannotBeSavedIsRefusedInPlainWords()
    {
        var server = Serve();
        var answer = await AskAsync(server, Get(server, "send", "X-File-Name: a.txt\r\n", "POST"));
        Assert.Equal(411, answer!.Status);
        Assert.Equal(400, (await AskAsync(server, Get(server, "send", "Content-Length: 1\r\n", "POST"), "a"u8.ToArray()))!.Status);
        Assert.Equal(400, (await AskAsync(server, Send(server, "%FF", 1), "a"u8.ToArray()))!.Status);
        // More than any disk holds: refused before anything is written, whatever has been sent already.
        answer = await AskAsync(server, Send(server, "huge.bin", 999_999_999_999_999_999), new byte[3_000_000]);
        Assert.Equal((507, "There isn't enough room on the PC for this file."), (answer!.Status, answer.Text));
        Assert.Equal("huge.bin wasn't saved: there isn't enough room for it", server.View().State);
        Assert.Empty(Received());

        server.Folder = Path.Combine(_folder, "gone");
        answer = await AskAsync(server, Send(server, "a.txt", 5), "hello"u8.ToArray());
        Assert.Equal(500, answer!.Status);
        Assert.StartsWith("The PC couldn't save this file.", answer.Text);
        Assert.StartsWith("a.txt wasn't saved: ", server.View().State);
        Assert.Empty(server.View().Arrivals);

        server.Folder = _folder; // and it goes on
        Assert.Equal(200, (await AskAsync(server, Send(server, "a.txt", 5), "hello"u8.ToArray()))!.Status);
    }

    [Fact]
    public async Task SomeRoomStaysFreeOnTheDisk()
    {
        var server = Serve(Limits with { SpareRoom = long.MaxValue / 2 });
        Assert.Equal(507, (await AskAsync(server, Send(server, "a.txt", 5), "hello"u8.ToArray()))!.Status);
        await UntilAsync(() => ListAsync(server).Result.GetProperty("room").ValueKind == JsonValueKind.Number); // the page then says so itself
        Assert.Equal(0, (await ListAsync(server)).GetProperty("room").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileCutShortLeavesNothingBehind(bool stopTheServer)
    {
        var server = Serve();
        using var socket = await ConnectAsync(server);
        await socket.SendAsync(Encoding.ASCII.GetBytes(Send(server, "video.mov", 10_000_000)));
        await socket.SendAsync(new byte[5_000_000]);
        await UntilAsync(() => server.View().State == "Getting video.mov, 50%");
        string part = Assert.Single(Received());
        Assert.Matches(@"^~phone-[0-9a-f]{16}\.part$", part);
        Assert.True((new DirectoryInfo(_folder).GetFiles().Single().Attributes & FileAttributes.Hidden) != 0);
        if (stopTheServer)
        {
            var watch = Stopwatch.StartNew();
            server.Dispose();
            Assert.Empty(Received()); // at once: the program may end next
            Assert.InRange(watch.ElapsedMilliseconds, 0, 2000);
            Assert.Null(await ReadAsync(socket));
        }
        else
        {
            socket.Dispose();
            await UntilAsync(() => server.View().State == "video.mov didn't arrive");
            Assert.Empty(Received());
            Assert.Equal(200, (await AskAsync(server, Get(server, "")))!.Status);
        }
        Assert.Empty(server.View().Arrivals);
    }

    // ---- to the phone ----

    [Fact]
    public async Task OnlyWhatIsOnTheListCanBeHad()
    {
        var server = Serve();
        string path = Share("budget \"2026\u202E.xlsx".Replace("\"", "'"), "figures"u8.ToArray());
        string save = Offer(server, path);
        var file = await AskAsync(server, Get(server, save));
        Assert.Equal((200, "figures", "application/octet-stream", "nosniff", "no-store"), (file!.Status, file.Text, file["Content-Type"], file["X-Content-Type-Options"], file["Cache-Control"]));
        Assert.Equal("attachment; filename=\"budget '2026.xlsx\"; filename*=UTF-8''budget%20%272026.xlsx", file["Content-Disposition"]);
        await UntilAsync(() => server.View().Offers[0].Sent);
        Assert.Equal("Sent budget '2026.xlsx", server.View().State);
        var head = await AskAsync(server, Get(server, save, method: "HEAD"));
        Assert.Equal((200, "7", 0), (head!.Status, head["Content-Length"], head.Body.Length));

        string id = save["save/".Length..];
        Assert.Matches("^[0-9a-f]{16}$", id);
        foreach (string other in new[] { "save/", "save/0123456789abcdef", "save/" + id + "/", "save/" + id + "0", "save/" + id.ToUpperInvariant() + "x", "save/..%2f..%2f", "save/../../", "save/" + Uri.EscapeDataString(path), "open/" + id, "send/" + id, "list/", "nothing" })
            Assert.Equal(404, (await AskAsync(server, Get(server, other)))!.Status);

        server.Withdraw([id]);
        Assert.Equal(404, (await AskAsync(server, Get(server, save)))!.Status);
        Assert.Empty(server.View().Offers);
    }

    [Fact]
    public async Task AnEmptyFileAndAnOddDateAreNoTrouble()
    {
        var server = Serve();
        var empty = await AskAsync(server, Get(server, Offer(server, Share("empty.txt", []))));
        Assert.Equal((200, "0", 0), (empty!.Status, empty["Content-Length"], empty.Body.Length));
        await UntilAsync(() => server.View().Offers[0].Sent);
        string odd = Share("odd.txt", "odd"u8.ToArray());
        PhoneZipTests.SetDate(odd, 0x7000_0000_0000_0000);
        Assert.Equal("odd", (await AskAsync(server, Get(server, Offer(server, odd))))!.Text);
    }

    [Fact]
    public async Task OnlyPicturesAndVideosAreShownInTheBrowser()
    {
        var server = Serve();
        foreach (var (name, type) in new (string, string?)[]
        {
            ("a.jpg", "image/jpeg"), ("a.JPEG", "image/jpeg"), ("a.png", "image/png"), ("a.gif", "image/gif"), ("a.webp", "image/webp"),
            ("a.heic", "image/heic"), ("a.mp4", "video/mp4"), ("a.MOV", "video/quicktime"),
            ("a.html", null), ("a.htm", null), ("a.svg", null), ("a.xml", null), ("a.xhtml", null), ("a.pdf", null), ("a.txt", null), ("a.jpg.html", null), ("jpg", null),
        })
        {
            string open = Offer(server, Share(name, "<script>alert(1)</script>"u8.ToArray()), "open");
            var shown = await AskAsync(server, Get(server, open));
            Assert.Equal((type is null ? 404 : 200, type ?? "text/plain; charset=utf-8", "nosniff"), (shown!.Status, shown["Content-Type"], shown["X-Content-Type-Options"]));
            var saved = await AskAsync(server, Get(server, open.Replace("open/", "save/")));
            Assert.Equal((200, "application/octet-stream"), (saved!.Status, saved["Content-Type"]));
            Assert.StartsWith("attachment; ", saved["Content-Disposition"]);
        }
        Assert.Equal(server.View().Offers.Select(o => o.Name is "a.html" or "a.htm" or "a.svg" or "a.xml" or "a.xhtml" or "a.pdf" or "a.txt" or "a.jpg.html" or "jpg"),
            (await ListAsync(server)).GetProperty("files").EnumerateArray().Select(f => !f.GetProperty("open").GetBoolean()));
    }

    [Fact]
    public async Task PartsOfAFileAreSentAndCountOnceTheyMakeItWhole()
    {
        var server = Serve();
        byte[] bytes = new byte[300_000];
        new Random(3).NextBytes(bytes);
        string path = Share("film.mp4", bytes), open = Offer(server, path, "open");

        var probe = await AskAsync(server, Get(server, open, "Range: bytes=0-1\r\n")); // how Safari begins with a video
        Assert.Equal((206, "bytes 0-1/300000", "2", "bytes", "video/mp4"), (probe!.Status, probe["Content-Range"], probe["Content-Length"], probe["Accept-Ranges"], probe["Content-Type"]));
        Assert.Equal(bytes[..2], probe.Body);
        string tag = probe["ETag"]!;
        var later = await AskAsync(server, Get(server, open, $"Range: bytes=200000-\r\nIf-Range: {tag}\r\n"));
        Assert.Equal((206, "bytes 200000-299999/300000"), (later!.Status, later["Content-Range"]));
        Assert.Equal(bytes[200_000..], later.Body);
        Assert.False(server.View().Offers[0].Sent);
        var middle = await AskAsync(server, Get(server, open, "Range: bytes=2-199999\r\n"));
        Assert.Equal(bytes[2..200_000], middle!.Body);
        await UntilAsync(() => server.View().Offers[0].Sent);
        Assert.Equal("Sent film.mp4", server.View().State);

        var outside = await AskAsync(server, Get(server, open, "Range: bytes=300000-\r\n"));
        Assert.Equal((416, "bytes */300000"), (outside!.Status, outside["Content-Range"]));
        // Another file by now: a part of it is no use to whoever has the start of the old one.
        File.WriteAllBytes(path, bytes[..1000]);
        var all = await AskAsync(server, Get(server, open, $"Range: bytes=500-\r\nIf-Range: {tag}\r\n"));
        Assert.Equal((200, "1000"), (all!.Status, all["Content-Length"]));
        Assert.Equal(bytes[..1000], all.Body);
    }

    [Fact]
    public async Task AFileOnTheListCanChangeAndGo()
    {
        var server = Serve();
        string path = Share("notes.txt", "old"u8.ToArray()), save = Offer(server, path);
        Assert.Equal(3, (await ListAsync(server)).GetProperty("files")[0].GetProperty("size").GetInt64());
        File.WriteAllText(path, "new and longer");
        Assert.Equal("new and longer", (await AskAsync(server, Get(server, save)))!.Text);
        File.Delete(path);
        var answer = await AskAsync(server, Get(server, save));
        Assert.Equal((404, "This file is no longer on the PC."), (answer!.Status, answer.Text));
        await UntilAsync(() => { _ = ListAsync(server).Result; return server.View().Offers[0].Gone; }); // the list says so by itself
        Assert.True((await ListAsync(server)).GetProperty("files")[0].GetProperty("gone").GetBoolean());

        using (var held = new FileStream(Share("held.txt", "h"u8.ToArray()), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            answer = await AskAsync(server, Get(server, Offer(server, held.Name)));
            Assert.Equal((503, "The PC couldn't read this file. Another program may be using it."), (answer!.Status, answer.Text));
        }
    }

    [Fact]
    public async Task OthersCanWorkWithAFileWhileItIsSent()
    {
        var server = Serve();
        string path = Share("big.bin", new byte[40_000_000]), save = Offer(server, path);
        using var phone = await ConnectAsync(server);
        phone.ReceiveBufferSize = 8192;
        await phone.SendAsync(Encoding.ASCII.GetBytes(Get(server, save)));
        await UntilAsync(() => server.View().State.StartsWith("Sending big.bin, ", StringComparison.Ordinal));
        File.Move(path, path + ".renamed");
        using (var write = new FileStream(path + ".renamed", FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) write.SetLength(1_000_000); // cut short meanwhile
        File.Delete(path + ".renamed");
        var answer = await ReadAsync(phone);
        Assert.Equal((200, "40000000"), (answer!.Status, answer["Content-Length"]));
        Assert.True(answer.Body.Length < 40_000_000); // it breaks off: the phone knows it doesn't have it all
        await UntilAsync(() => server.View().State == "big.bin wasn't sent to its end");
        Assert.False(server.View().Offers[0].Sent);
    }

    [Fact]
    public async Task AFolderGoesAsAZip()
    {
        var server = Serve();
        byte[] big = new byte[500_000];
        new Random(4).NextBytes(big);
        Share("Trip/big.bin", big);
        Share("Trip/sub/note.txt", "hello"u8.ToArray());
        using var held = new FileStream(Share("Trip/held.txt", "h"u8.ToArray()), FileMode.Open, FileAccess.Read, FileShare.None);
        string save = Offer(server, Path.Combine(_shared, "Trip"));
        var list = (await ListAsync(server)).GetProperty("files")[0];
        Assert.Equal(("Trip", true, false), (list.GetProperty("name").GetString(), list.GetProperty("folder").GetBoolean(), list.GetProperty("open").GetBoolean()));

        var answer = await AskAsync(server, Get(server, save, "Range: bytes=5-\r\n")); // made as it goes: there are no parts of it
        Assert.Equal((200, "application/octet-stream", "attachment; filename=\"Trip.zip\"; filename*=UTF-8''Trip.zip", null), (answer!.Status, answer["Content-Type"], answer["Content-Disposition"], answer["Content-Length"]));
        using var zip = new ZipArchive(new MemoryStream(answer.Body));
        Assert.Equal(["Trip/", "Trip/big.bin", "Trip/sub/", "Trip/sub/note.txt"], zip.Entries.Select(e => e.FullName));
        var read = new MemoryStream();
        zip.GetEntry("Trip/big.bin")!.Open().CopyTo(read);
        Assert.Equal(big, read.ToArray());
        await UntilAsync(() => server.View().Offers[0].Sent);
        Assert.Equal("Sent Trip.zip, without held.txt: links, or files that couldn't be read", server.View().State);

        Assert.Equal((200, 0), (await AskAsync(server, Get(server, save, method: "HEAD"))) is { } head ? (head.Status, head.Body.Length) : default);
        held.Dispose();
        Directory.Delete(Path.Combine(_shared, "Trip"), true);
        Assert.Equal(404, (await AskAsync(server, Get(server, save)))!.Status);
    }

    [Fact]
    public void TheListTakesFilesAndFoldersOnADisk()
    {
        var server = Serve();
        string a = Share("a.txt", "a"u8.ToArray());
        Assert.Null(server.Offer([a, _shared, a.ToUpperInvariant()])); // once is enough
        Assert.Equal([("a.txt", false, 1L), ("to the phone", true, -1L)], server.View().Offers.Select(o => (o.Name, o.IsFolder, o.Size)));
        Assert.StartsWith("1 item wasn't added", server.Offer([Path.Combine(_shared, "missing.txt")]));
        Assert.StartsWith("3 items weren't added", server.Offer([Path.GetPathRoot(_shared)!, "a.txt", "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"]));
        Assert.Equal(2, server.View().Offers.Count);

        // More than there is room for: none of them, not just the first.
        for (int i = 0; i < PhoneServer.MaxOffers; i++) Share($"many/{i}.txt", []);
        string[] many = Directory.GetFiles(Path.Combine(_shared, "many"));
        Assert.StartsWith("Nothing was added: the list holds 500 files and folders at most.", server.Offer(many));
        Assert.Equal(2, server.View().Offers.Count);
        // As many as it holds, counting those on it already once.
        Assert.Null(server.Offer([a, .. many[2..], many[2].ToUpperInvariant()]));
        Assert.Equal(PhoneServer.MaxOffers, server.View().Offers.Count);
        Assert.Equal(PhoneServer.MaxOffers, server.View().Offers.Select(o => o.Id).Distinct().Count());
        Assert.Null(server.Offer(many[2..]));
        Assert.StartsWith("Nothing was added", server.Offer([many[0]]));
    }

    [Fact]
    public async Task TheListAnswersAsSoonAsItChanges()
    {
        var server = Serve(Limits with { Hold = TimeSpan.FromMilliseconds(1500) });
        var list = await ListAsync(server);
        string version = list.GetProperty("version").GetString()!;
        Assert.Equal((0, JsonValueKind.Null), (list.GetProperty("files").GetArrayLength(), list.GetProperty("over").ValueKind));
        var watch = Stopwatch.StartNew();
        Assert.Equal(version, (await ListAsync(server, version)).GetProperty("version").GetString());
        Assert.InRange(watch.ElapsedMilliseconds, 1200, 10_000); // nothing new: it was held

        var waiting = ListAsync(server, version);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        Offer(server, Share("Käse.txt", "abc"u8.ToArray()));
        var file = (await waiting).GetProperty("files")[0];
        Assert.Equal(("Käse.txt", 3, false, false, false), (file.GetProperty("name").GetString(), file.GetProperty("size").GetInt64(), file.GetProperty("folder").GetBoolean(), file.GetProperty("open").GetBoolean(), file.GetProperty("gone").GetBoolean()));
    }

    // ---- the end ----

    [Fact]
    public async Task ClosingTellsThePhoneAndThenNothingListens()
    {
        var server = Serve(Limits with { Hold = TimeSpan.FromSeconds(10) });
        string version = (await ListAsync(server)).GetProperty("version").GetString()!;
        int port = new Uri(server.View().Url!).Port;
        var waiting = ListAsync(server, version);
        await Task.Delay(100);
        server.Dispose();
        Assert.Equal("closed", (await waiting).GetProperty("over").GetString());
        Assert.Null(server.View().Url);
        // Another can have the port, once Windows is done with the last connection: quicker than finding out that nobody
        // answers there.
        await UntilAsync(() => IsFree(port));
        server.Dispose();
        server.NewCode();
        Assert.Null(server.View().Url);
    }

    [Fact]
    public async Task ItStopsByItselfWhenNoPhoneUsesItAndCanStartAgain()
    {
        var server = Serve(Limits with { Idle = TimeSpan.FromMilliseconds(1200) });
        for (int i = 0; i < 7; i++) // more than that altogether
        {
            await Task.Delay(200);
            Assert.Equal(200, (await AskAsync(server, Get(server, "list")))!.Status);
        }
        string url = server.View().Url!;
        await UntilAsync(() => server.View().Url is null);
        Assert.StartsWith("Stopped: no phone used it for ", server.View().State);
        Assert.False(server.View().Connected);

        Assert.Null(server.Start(IPAddress.Loopback));
        Assert.NotEqual(new Uri(url).AbsolutePath, new Uri(server.View().Url!).AbsolutePath);
        Assert.Equal(PhoneStatus.Waiting, server.View().State);
        // Others' requests don't keep it going.
        Assert.Equal(200, (await AskAsync(server, Get(server, "list")))!.Status);
        for (int i = 0; i < 100 && server.View().Url is not null; i++)
        {
            try { await AskAsync(server, "GET / HTTP/1.1\r\nHost: x\r\n\r\n", from: Other); } catch (Exception e) when (e is SocketException or ArgumentNullException) { break; }
            await Task.Delay(30);
        }
        await UntilAsync(() => server.View().Url is null);
    }

    [Fact]
    public void ItListensOnlyOnAPrivateAddressAndNeverForAnAdministrator()
    {
        using var server = new PhoneServer("PC", _folder, Limits);
        foreach (string address in new[] { "0.0.0.0", "8.8.8.8", "100.64.0.1", "::1", "::", "fe80::1", "255.255.255.255" })
        {
            Assert.False(string.IsNullOrEmpty(server.Start(IPAddress.Parse(address))));
            Assert.Null(server.View().Url);
        }
        Assert.Equal("This PC is no longer on that network.", server.Start(IPAddress.Parse("192.168.253.254"))); // not one of this PC's
        using var real = new PhoneServer("PC", _folder);
        if (Environment.IsPrivilegedProcess) Assert.Equal(PhoneServer.NotAsAdministrator, real.Start(IPAddress.Loopback));
        Assert.Null(real.View().Url);
    }

    static bool IsFree(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        try { socket.Bind(new IPEndPoint(IPAddress.Loopback, port)); return true; }
        catch (SocketException) { return false; }
    }

    [Fact]
    public async Task StartsAtTheSameTimeLeaveNothingListening()
    {
        var ports = Enumerable.Range(PhoneLimits.FirstPort, PhoneLimits.LastPort - PhoneLimits.FirstPort + 1).Where(IsFree).ToList();
        var server = Serve();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() => server.Start(IPAddress.Loopback), TaskCreationOptions.LongRunning)));
        server.Stop();
        await UntilAsync(() => ports.RemoveAll(IsFree) >= 0 && ports.Count == 0); // free again, each at one time or another: these tests may run twice on this PC
    }

    [Fact]
    public void ItUsesOnlyThePortsTheStoreVersionMayOpen()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "Anything.sln"))) repo = repo.Parent!;
        XNamespace desktop2 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/2";
        var manifest = XDocument.Load(Path.Combine(repo.FullName, "build", "Store", "AppxManifest.xml"));
        var rule = Assert.Single(manifest.Descendants(desktop2 + "Rule"));
        Assert.Equal(["in", "TCP", "48700", "48719", "domainAndPrivate"], rule.Attributes().Select(a => a.Value)); // never on a public network
        Assert.Equal((48700, 48719), (PhoneLimits.FirstPort, PhoneLimits.LastPort));

        var taken = new HashSet<int>();
        for (int i = 0; i < 12; i++) taken.Add(new Uri(Serve().View().Url!).Port);
        Assert.Equal(12, taken.Count); // one another has is passed over
        Assert.All(taken, port => Assert.InRange(port, 48700, 48719));
    }
}
