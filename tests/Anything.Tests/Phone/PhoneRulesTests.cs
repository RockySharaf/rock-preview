using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Anything.Core.Phone;

namespace Anything.Tests.Phone;

/// <summary>What the phone's server goes by, without a connection: names, requests, ranges, networks, words.</summary>
public class PhoneRulesTests
{
    // ---- names ----

    [Theory]
    [InlineData("IMG_2041.HEIC", "IMG_2041.HEIC")]
    [InlineData("Ferienfotos – Köln 2026 🏖.jpg", "Ferienfotos – Köln 2026 🏖.jpg")]
    [InlineData("..\\..\\Windows\\System32\\evil.dll", "evil.dll")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\me\\a.txt", "a.txt")]
    [InlineData("\\\\server\\share\\a.txt", "a.txt")]
    [InlineData("photos/", "file")]
    [InlineData("", "file")]
    [InlineData(".", "file")]
    [InlineData("..", "file")]
    [InlineData("...  ", "file")]
    [InlineData("a.txt:hidden.exe", "a.txt_hidden.exe")]
    [InlineData("a.txt::$DATA", "a.txt__$DATA")]
    [InlineData("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt")]
    [InlineData("a\0b\nc\rd\te\u007ff\u0085g.txt", "abcdefg.txt")]
    [InlineData("invoice\u202Egpj.exe", "invoicegpj.exe")] // shown as "invoiceexe.jpg"
    [InlineData("\u2066a\u2069\u200E\u200F\u061C\uFEFFb\u2028.txt", "ab.txt")]
    [InlineData("setup.exe.", "setup.exe")]
    [InlineData("setup.exe . . ", "setup.exe")]
    [InlineData("  spaces.txt  ", "spaces.txt")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("nul.tar.gz", "_nul.tar.gz")]
    [InlineData("Aux ", "_Aux")]
    [InlineData("prn .jpg", "_prn .jpg")]
    [InlineData("COM1", "_COM1")]
    [InlineData("com0.txt", "_com0.txt")]
    [InlineData("COM\u00B9.txt", "_COM\u00B9.txt")]
    [InlineData("lpt\u00B3", "_lpt\u00B3")]
    [InlineData("CONIN$", "_CONIN$")]
    [InlineData("conout$.log", "_conout$.log")]
    [InlineData("COM10.txt", "COM10.txt")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("CO\u200EN", "_CON")] // a device once what shows nothing is out
    [InlineData("desktop.ini", "desktop.ini_")]
    [InlineData("Desktop.INI", "Desktop.INI_")]
    [InlineData("holiday.lnk", "holiday.lnk_")]
    [InlineData("site.URL", "site.URL_")]
    [InlineData("x.scf", "x.scf_")]
    [InlineData("x.library-ms", "x.library-ms_")]
    [InlineData("pictures.{2559A1F2-21D7-11D4-BDAF-00C04F60B9F0}", "pictures._2559A1F2-21D7-11D4-BDAF-00C04F60B9F0}")]
    [InlineData("e\u0301te\u0301.txt", "\u00E9t\u00E9.txt")] // an iPhone's way to write "été"
    public void ANameFromThePhoneIsOnlyEverAName(string sent, string saved)
    {
        string name = PhoneNames.ForSaving(sent);
        Assert.Equal(saved, name);
        Assert.Equal(name, Path.GetFileName(name));
        Assert.Equal(name, PhoneNames.ForSaving(name)); // nothing is left to change
    }

    [Fact]
    public void HalfACharacterInANameIsNoTrouble()
        => Assert.Equal("a\uFFFDb.txt", PhoneNames.ForSaving("a\uD83Db.txt"));

    [Fact]
    public void ALongNameKeepsItsExtension()
    {
        string name = PhoneNames.ForSaving(new string('a', 300) + ".jpeg");
        Assert.Equal(new string('a', PhoneNames.MaxLength - 5) + ".jpeg", name);
        // Never through the middle of a character, which takes two places.
        name = PhoneNames.ForSaving(new string('a', PhoneNames.MaxLength - 5) + "🏖🏖🏖.jpg");
        Assert.Equal(new string('a', PhoneNames.MaxLength - 5) + ".jpg", name);
        // What follows the last dot is no extension when it is that long.
        Assert.Equal(PhoneNames.MaxLength, PhoneNames.ForSaving("a." + new string('b', 300)).Length);
        Assert.Equal(40, PhoneNames.ForSaving(new string('a', 300) + ".txt", 40).Length);
        Assert.Equal(PhoneNames.MaxLength, PhoneNames.ForSaving(new string('a', 300) + ".lnk").Length);
        Assert.DoesNotContain(".lnk", PhoneNames.ForSaving(new string('a', 300) + ".lnk")[^4..]);
    }

    [Theory]
    [InlineData("photo.jpg", 1, "photo.jpg")]
    [InlineData("photo.jpg", 2, "photo (2).jpg")]
    [InlineData("a.tar.gz", 3, "a.tar (3).gz")]
    [InlineData("README", 2, "README (2)")]
    [InlineData(".gitignore", 2, ".gitignore (2)")]
    public void ACopyGetsANumber(string name, int copy, string numbered) => Assert.Equal(numbered, PhoneNames.Numbered(name, copy));

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData("K%C3%B6ln%20%F0%9F%8F%96.jpg", "Köln 🏖.jpg")]
    [InlineData("100%25.txt", "100%.txt")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("a b", null)] // the page would have encoded it
    [InlineData("a\u00E9", null)]
    [InlineData("%", null)]
    [InlineData("%4", null)]
    [InlineData("%zz", null)]
    [InlineData("%+1", null)]
    [InlineData("%FF%FE", null)] // not UTF-8
    [InlineData("%C0%AF", null)] // "/" the long way round
    [InlineData("%ED%A0%80", null)] // half a character
    public void ANameInAHeaderIsPercentEncodedUtf8(string? value, string? name) => Assert.Equal(name, PhoneNames.FromHeader(value));

    [Theory]
    [InlineData("budget.xlsx", "attachment; filename=\"budget.xlsx\"; filename*=UTF-8''budget.xlsx")]
    [InlineData("a\"; x=\"b\r\nSet-Cookie: c", "attachment; filename=\"a__ x=_bSet-Cookie: c\"; filename*=UTF-8''a%22%3B%20x%3D%22bSet-Cookie%3A%20c")]
    [InlineData("Köln 100%.txt", "attachment; filename=\"K_ln 100_.txt\"; filename*=UTF-8''K%C3%B6ln%20100%25.txt")]
    [InlineData("x\u202Egpj.exe", "attachment; filename=\"xgpj.exe\"; filename*=UTF-8''xgpj.exe")]
    public void ANameCannotEndItsHeader(string name, string value)
    {
        Assert.Equal(value, PhoneNames.Disposition(name, open: false));
        Assert.All(value, c => Assert.InRange(c, ' ', '~'));
        Assert.Equal("inline" + value["attachment".Length..], PhoneNames.Disposition(name, open: true));
    }

    // ---- requests ----

    static PhoneRequest? Parse(string request, out int refusal) => PhoneRequest.Parse(Encoding.Latin1.GetBytes(request), out refusal);

    [Fact]
    public void ARequestIsTakenApart()
    {
        var r = Parse("POST /abc/list?v=2 HTTP/1.1\r\nHost: 192.168.1.20:48700\r\ncontent-length: 012 \r\nX-File-Name:\ta%20b\r\nAccept: a\r\nAccept: b\r\nX-Empty:\r\n\r\n", out _)!;
        Assert.Equal(("POST", "abc", "/list", "v=2", 12L), (r.Method, r.Code, r.Rest, r.Query, r.ContentLength));
        Assert.Equal(("192.168.1.20:48700", "a%20b", "a, b", "", null), (r["host"], r["X-File-Name"], r["ACCEPT"], r["x-empty"], r["Origin"]));

        r = Parse("GET /abc HTTP/1.1\r\nHost: h\r\n\r\n", out _)!;
        Assert.Equal(("abc", "", "", null), (r.Code, r.Rest, r.Query, r.ContentLength));
        r = Parse("GET /abc/save/12?x=/y HTTP/1.1\r\nHost: h\r\n\r\n", out _)!;
        Assert.Equal(("abc", "/save/12", "x=/y"), (r.Code, r.Rest, r.Query));
        r = Parse("GET / HTTP/1.1\r\nHost: h\r\n\r\n", out _)!;
        Assert.Equal(("", ""), (r.Code, r.Rest));
    }

    [Theory]
    [InlineData("GET  / HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1 \r\nHost: h\r\n\r\n", 400)]
    [InlineData(" GET / HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("\r\nGET / HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET /\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET http://h/ HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("OPTIONS * HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET /\u00E9 HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET /\t HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("G(T / HTTP/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET / http/1.1\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.0\r\nHost: h\r\n\r\n", 505)]
    [InlineData("PRI /x HTTP/2.0\r\nHost: h\r\n\r\n", 505)]
    [InlineData("GET / HTTP/1.1\r\n\r\n", 400)] // no Host
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\nHost: h\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost : h\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\n folded\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\n\tfolded: x\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\nno colon\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\n: x\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\nX: a\vb\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\nX\u00E9: a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\nOrigin: http://h\r\nOrigin: http://h\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\ntransfer-encoding: identity\r\nContent-Length: 1\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nTransfer-Encoding:\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1\r\nContent-Length: 1\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1, 1\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: +1\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: -1\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 0x10\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 1 0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length:\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 99999999999999999999\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\nHost: h\r\nContent-Length: \u0661\r\n\r\n", 400)]
    public void WhatCouldBeReadInTwoWaysIsRefused(string request, int status)
    {
        Assert.Null(Parse(request, out int refusal));
        Assert.Equal(status, refusal);
    }

    [Fact]
    public void SixtyFourHeadersAreTheMost()
    {
        static string With(int headers) => "GET / HTTP/1.1\r\nHost: h\r\n" + string.Concat(Enumerable.Range(1, headers - 1).Select(i => $"X-{i}: {i}\r\n")) + "\r\n";
        Assert.NotNull(Parse(With(64), out _));
        Assert.Null(Parse(With(65), out int refusal));
        Assert.Equal(431, refusal);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\n\r\nrest", 27)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\n\r", 0)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\n", 0)]
    [InlineData("GET / HTTP/1.1\nHost: h\n\n", -1)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\n\r\n", -1)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\r\r\n", -1)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\rX: y\r\n\r\n", -1)]
    [InlineData("GET / HTTP/1.1\r\nHost: h\0\r\n\r\n", -1)]
    [InlineData("\n", -1)]
    public void AHeadEndsAtItsBlankLineAndHalfLineBreaksEndIt(string bytes, int length)
    {
        byte[] all = Encoding.Latin1.GetBytes(bytes);
        Assert.Equal(length, PhoneRequest.HeadLength(all, 0));
        int looked = 0, found = 0; // and so it is when it comes a byte at a time
        for (int have = 1; have <= all.Length && found == 0; looked = have++) found = PhoneRequest.HeadLength(all.AsSpan(0, have), looked);
        Assert.Equal(length, found);
    }

    // ---- parts of a file ----

    [Theory]
    [InlineData(null, 200, 0, 100)]
    [InlineData("bytes=0-1", 206, 0, 2)] // Safari's first question about a video
    [InlineData("bytes=0-", 206, 0, 100)]
    [InlineData("bytes=10-19", 206, 10, 10)]
    [InlineData("Bytes=99-", 206, 99, 1)]
    [InlineData("bytes=90-500", 206, 90, 10)]
    [InlineData("bytes=-10", 206, 90, 10)]
    [InlineData("bytes=-500", 206, 0, 100)]
    [InlineData("bytes=100-", 416, 0, 0)]
    [InlineData("bytes=100-200", 416, 0, 0)]
    [InlineData("bytes=-0", 416, 0, 0)]
    [InlineData("bytes=20-10", 200, 0, 100)]
    [InlineData("bytes=0-1,5-6", 200, 0, 100)]
    [InlineData("bytes=-", 200, 0, 100)]
    [InlineData("bytes=", 200, 0, 100)]
    [InlineData("bytes=a-b", 200, 0, 100)]
    [InlineData("bytes= 1-2", 200, 0, 100)]
    [InlineData("bytes=1-9999999999999999999999", 200, 0, 100)]
    [InlineData("items=0-1", 200, 0, 100)]
    public void OneRangeOfBytesIsAnswered(string? range, int status, long start, long count)
        => Assert.Equal((status, start, count), PhoneRange.Read(range, 100));

    [Fact]
    public void AnEmptyFileHasNoParts()
    {
        Assert.Equal((200, 0L, 0L), PhoneRange.Read(null, 0));
        Assert.Equal((416, 0L, 0L), PhoneRange.Read("bytes=0-", 0));
    }

    [Fact]
    public void PartsJoinWhereTheyMeet()
    {
        var parts = new List<(long, long)>();
        foreach (var (start, end) in new (long, long)[] { (50, 60), (0, 10), (80, 90), (20, 30) }) PhoneRange.Join(parts, start, end);
        Assert.Equal([(0, 10), (20, 30), (50, 60), (80, 90)], parts);
        PhoneRange.Join(parts, 10, 20);
        Assert.Equal([(0, 30), (50, 60), (80, 90)], parts);
        PhoneRange.Join(parts, 25, 85);
        Assert.Equal([(0, 90)], parts);
        PhoneRange.Join(parts, 40, 50);
        PhoneRange.Join(parts, 90, 100);
        Assert.Equal([(0, 100)], parts);
    }

    // ---- networks ----

    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("169.254.10.10", true)]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.169.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:192.168.1.20", false)]
    public void OnlyPrivateAddressesCount(string address, bool isPrivate) => Assert.Equal(isPrivate, PhoneNetwork.IsPrivate(IPAddress.Parse(address)));

    static PhoneNetwork.Candidate Adapter(string name, NetworkInterfaceType type, bool gateway, params string[] addresses)
        => new("{" + name + "}", name, name + " adapter", type, true, gateway, [.. addresses.Select(IPAddress.Parse)]);

    [Fact]
    public void TheLikeliestNetworkComesFirst()
    {
        var found = PhoneNetwork.Choose(
        [
            Adapter("Hotspot", NetworkInterfaceType.Wireless80211, false, "192.168.137.1"),
            Adapter("Ethernet", NetworkInterfaceType.Ethernet, true, "fe80::1", "192.168.1.10"),
            Adapter("Old", NetworkInterfaceType.Ethernet, false, "169.254.3.4"),
            Adapter("Wi-Fi", NetworkInterfaceType.Wireless80211, true, "192.168.1.20", "2001:db8::1"),
        ]);
        Assert.Equal(["Wi-Fi (192.168.1.20)", "Ethernet (192.168.1.10)", "Hotspot (192.168.137.1)"], found.Select(a => a.ToString()));
        Assert.Equal("{Wi-Fi}", found[0].AdapterId);
    }

    [Fact]
    public void NetworksNoPhoneIsOnAreLeftOut()
    {
        Assert.Empty(PhoneNetwork.Choose(
        [
            Adapter("Loopback", NetworkInterfaceType.Loopback, false, "127.0.0.1", "192.168.5.5"),
            Adapter("Tunnel", NetworkInterfaceType.Tunnel, true, "10.8.0.2"),
            Adapter("WireGuard", (NetworkInterfaceType)53, true, "10.7.0.2"),
            Adapter("vEthernet (Default Switch) Hyper-V Virtual Ethernet", NetworkInterfaceType.Ethernet, false, "172.20.0.1"),
            Adapter("VMware Network Adapter VMnet8", NetworkInterfaceType.Ethernet, false, "192.168.80.1"),
            Adapter("Mobile", NetworkInterfaceType.Wwanpp, true, "100.70.1.2"),
            Adapter("Office", NetworkInterfaceType.Ethernet, true, "8.8.4.4"),
            Adapter("Off", NetworkInterfaceType.Ethernet, true, "192.168.1.9") with { Up = false },
        ]));
        // A virtual switch can be the way to the real network, and an address the PC gave itself is better than none.
        Assert.Single(PhoneNetwork.Choose([Adapter("Hyper-V Virtual Ethernet", NetworkInterfaceType.Ethernet, true, "192.168.1.9")]));
        Assert.Single(PhoneNetwork.Choose([Adapter("Ethernet", NetworkInterfaceType.Ethernet, false, "169.254.3.4")]));
    }

    [Fact]
    public void ThisPcsOwnNetworksCanBeAsked()
    {
        foreach (var address in PhoneNetwork.Find())
        {
            Assert.True(PhoneNetwork.IsPrivate(address.Address));
            PhoneNetwork.IsPublic(address.AdapterId); // whatever it is, it is an answer
        }
        Assert.False(PhoneNetwork.IsPublic("no adapter"));
        Assert.False(PhoneNetwork.IsPublic(Guid.Empty.ToString("B")));
    }

    // ---- words ----

    [Fact]
    public void TheLineSaysWhatIsMoving()
    {
        static PhoneTransfer Moving(string? offer, string name, long total, long done) => new(() => { }, offer, name, total) { Done = done };
        Assert.Equal("Getting IMG_2041.HEIC, 45%", PhoneStatus.Moving([Moving(null, "IMG_2041.HEIC", 1000, 459)]));
        Assert.Equal("Sending budget.xlsx, 0%", PhoneStatus.Moving([Moving("1", "budget.xlsx", 1000, 0)]));
        Assert.Equal("Sending empty.txt, 100%", PhoneStatus.Moving([Moving("1", "empty.txt", 0, 0)]));
        Assert.Equal($"Sending Photos.zip, {1.5:0.0} MB", PhoneStatus.Moving([Moving("1", "Photos.zip", -1, 1536 * 1024)]));
        Assert.Equal("Getting a.jpg, 10% (and 2 more)", PhoneStatus.Moving([Moving("1", "b", 5, 1), Moving(null, "a.jpg", 10, 1), Moving("2", "c", 5, 1)]));
    }

    [Fact]
    public void TheLineNamesWhatAZipIsWithout()
    {
        Assert.Equal("Sent Photos.zip", PhoneStatus.Sent("Photos.zip", []));
        Assert.Equal("Sent Photos.zip, without a.txt: links, or files that couldn't be read", PhoneStatus.Sent("Photos.zip", ["Photos/sub/a.txt"]));
        Assert.Equal("Sent Photos.zip, without a, b, c and 2 more: links, or files that couldn't be read", PhoneStatus.Sent("Photos.zip", ["a", "x/b", "c", "d", "e"]));
    }

    [Theory]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 Version/17.5 Mobile/15E148 Safari/604.1", "iPhone")]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 12_2 like Mac OS X) AppleWebKit/605.1.15", "iPad")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 Version/17.5 Safari/605.1.15", "iPad or Mac")]
    [InlineData("Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 Chrome/126.0.0.0 Mobile Safari/537.36", "Android phone")]
    [InlineData("Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 Chrome/126.0.0.0 Safari/537.36", "Android tablet")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/126.0.0.0", "a computer")]
    [InlineData("<b>curl</b>", "a phone")]
    [InlineData(null, "a phone")]
    public void APhoneIsCalledByOneOfOurWords(string? userAgent, string device) => Assert.Equal(device, PhoneStatus.Device(userAgent));
}
