namespace Anything.Core.Phone;

/// <summary>What the phone's server allows, so that nobody on the network can wear it out. Tests shorten the times.</summary>
internal sealed record PhoneLimits
{
    /// <summary>The ports it uses, one at a time. The Store package's firewall rule opens exactly these.</summary>
    public const int FirstPort = 48700, LastPort = 48719;

    /// <summary>Connections at a time.</summary>
    public int Connections { get; init; } = 12;

    /// <summary>Of those, what one caller other than the phone can have, and all such callers together: the phone always gets in.</summary>
    public int PerStranger { get; init; } = 4;
    public int Strangers { get; init; } = 8;

    /// <summary>Wrong codes after which a caller is ignored.</summary>
    public int WrongTries { get; init; } = 20;

    /// <summary>For the whole head of a request.</summary>
    public TimeSpan Head { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Without a byte of a file the phone is sending.</summary>
    public TimeSpan Body { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Without the phone taking anything of an answer, or ending its side once it has all of it. Longer: a phone asks
    /// whether to save a file when it has already begun to come, and takes it once its owner has said yes.
    /// </summary>
    public TimeSpan Answer { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long the list of files is held back while it hasn't changed.</summary>
    public TimeSpan Hold { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How often at most the files on the list, and the room on the disk, are looked at again.</summary>
    public TimeSpan Look { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Without a request from the phone, before the server stops by itself.</summary>
    public TimeSpan Idle { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>What stays free on the disk the phone's files are saved to.</summary>
    public long SpareRoom { get; init; } = 500L * 1024 * 1024;

    /// <summary>Tests only (GitHub runs them as an administrator, on this PC's own loopback address).</summary>
    public bool AllowAdministrator { get; init; }
}
