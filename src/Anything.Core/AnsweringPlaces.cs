namespace Anything.Core;

/// <summary>
/// Which computers answer, for whoever can't stand still to find out, as while files are dragged over folders: a folder
/// on another computer is asked about on a thread of its own, once for all those on the same share, and counts as not
/// answering until it has.
/// </summary>
/// <param name="reaches">Whether the computer a share is on answers. May take long: it is asked off the caller's thread.</param>
public sealed class AnsweringPlaces(Func<string, bool> reaches)
{
    readonly Dictionary<string, SlowAnswer<string>> _asked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether this place can be asked for without waiting: it is on this PC, or its computer has answered.</summary>
    public bool Answers(string place)
    {
        if (!NetworkPlaces.MayKeepWaiting(place)) return true;
        string share = Path.GetPathRoot(place) is { Length: > 0 } root ? root : place;
        if (!_asked.TryGetValue(share, out var asked))
            _asked[share] = asked = new("Ask " + share, () => reaches(share) ? share : null);
        return asked.Answer is { IsCompleted: true, Result: not null };
    }

    /// <summary>
    /// Asks again from now on: a computer may be switched on or off meanwhile. One that hasn't answered yet isn't asked a
    /// second time beside the first, however often a drag comes back to it.
    /// </summary>
    public void Forget()
    {
        foreach (string share in _asked.Where(a => a.Value.Answer.IsCompleted).Select(a => a.Key).ToArray()) _asked.Remove(share);
    }
}
