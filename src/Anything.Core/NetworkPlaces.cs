using Anything.Core.Content.Extract;
using Anything.Core.Indexing;

namespace Anything.Core;

/// <summary>
/// Which places can keep whoever asks about them waiting: those on another computer, as Windows may take 20 seconds or
/// more to say that one doesn't answer. Told from the path and the kind of its drive letter alone, so asking is quick.
/// </summary>
public static class NetworkPlaces
{
    /// <summary>Whether the path is on a share (\\server\share, WSL's too) or on a drive letter mapped to one.</summary>
    public static bool IsOnNetwork(string path) => FileByteSource.IsNetworkPath(path.Replace('/', '\\'));

    /// <summary>
    /// Whether opening this place may wait for another computer: one on the network, a mapped drive Windows remembers but
    /// hasn't connected, or one of the user's folders by its shell name ("shell:Downloads"), which can have been moved to a
    /// server.
    /// </summary>
    public static bool MayKeepWaiting(string location)
        => IsOnNetwork(location) || location.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || ShareToConnect(location) != null;

    /// <summary>
    /// Connects a mapped drive that Windows remembers but hasn't connected (its server was off at sign-in), as File Explorer
    /// does when one is opened; nothing asks for a password. Any other path is left alone. Returns Windows' error, 0 for
    /// none. It waits for the server: never on the window's thread.
    /// </summary>
    public static int Connect(string location)
    {
        if (ShareToConnect(location) is not { } share) return 0;
        var resource = new DrivesNative.NETRESOURCEW { dwType = 1 /* RESOURCETYPE_DISK */, lpLocalName = location[..2], lpRemoteName = share };
        return DrivesNative.WNetAddConnection2W(ref resource, null, null, 0 /* the drive is remembered already; no prompt */);
    }

    /// <summary>The share of a mapped drive that isn't connected now, or null: from what Windows remembers, without asking the server.</summary>
    static string? ShareToConnect(string location)
    {
        if (location.Length < 2 || location[1] != ':' || !char.IsAsciiLetter(location[0])) return null;
        try
        {
            if (Drives.KindOf(location[..2]) != DriveKind.Unknown) return null; // it is there
            var buffer = new char[1024];
            int size = buffer.Length;
            if (DrivesNative.WNetGetConnectionW(location[..2], buffer, ref size) != 1201 /* ERROR_CONNECTION_UNAVAIL: remembered, not connected */) return null;
            int end = Array.IndexOf(buffer, '\0');
            return end > 0 ? new string(buffer, 0, end) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    /// <summary>
    /// Whether an error (Windows' own number, or a COM one made from it) means that the other computer wasn't reached. A
    /// folder that isn't there, or that asks for a password, is an answer: its computer is up.
    /// </summary>
    public static bool NotReached(int error)
    {
        if ((error & 0xFFFF0000) == 0x80070000) error &= 0xFFFF; // HRESULT_FROM_WIN32
        return error is 53      // ERROR_BAD_NETPATH
            or 55               // ERROR_DEV_NOT_EXIST: the share's connection is gone
            or 59               // ERROR_UNEXP_NET_ERR
            or 64               // ERROR_NETNAME_DELETED: the server went away
            or 121              // ERROR_SEM_TIMEOUT
            or 1203             // ERROR_NO_NET_OR_BAD_PATH
            or 1222             // ERROR_NO_NETWORK
            or 1225             // ERROR_CONNECTION_REFUSED
            or 1231 or 1232     // ERROR_NETWORK_UNREACHABLE, ERROR_HOST_UNREACHABLE
            or 1236             // ERROR_CONNECTION_ABORTED
            or 1256             // ERROR_HOST_DOWN
            or 1460;            // ERROR_TIMEOUT
    }
}
