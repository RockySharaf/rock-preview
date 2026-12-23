namespace Anything.Core;

/// <summary>
/// When the nightly update is due: once a day at a time of day (11:00 PM unless changed), local time. And whether updates
/// can install by themselves at all, and one that did may go in once it has downloaded.
/// </summary>
public static class NightlyUpdate
{
    /// <summary>The last time it was due at or before <paramref name="nowUtc"/>, as UTC: today's, or yesterday's while it isn't that time yet.</summary>
    public static DateTime LastSlot(DateTime nowUtc, TimeSpan at, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone);
        var today = local.Date + at;
        var slot = today <= local ? today : today.AddDays(-1);
        // A time a clock change skips (the hour lost in spring) runs an hour later, at the same instant as the next valid one.
        if (zone.IsInvalidTime(slot)) slot = slot.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(slot, DateTimeKind.Unspecified), zone);
    }

    /// <summary>Whether it is due: a slot has come since the one last done.</summary>
    public static bool Due(DateTime lastDoneUtc, DateTime nowUtc, TimeSpan at, TimeZoneInfo? zone = null)
        => lastDoneUtc < LastSlot(nowUtc, at, zone);

    /// <summary>
    /// Why updates never install by themselves here, as Settings › General says it, or null when they can: that takes the
    /// installed copy, just for this user, with nothing about it that makes Windows ask for permission, as nobody may be
    /// there to answer.
    /// </summary>
    public static string? WhyNot(bool installed, bool forEveryone, bool asAdministrator)
        => !installed ? "This copy isn't installed, so it can't update itself. Check for updates, on the About page, looks for a new version."
            : forEveryone ? "Rock Preview is installed for everyone on this PC, so Windows asks for permission each time. Check for updates, on the About page, installs a new version."
            : asAdministrator ? "Rock Preview doesn't update itself while it runs as administrator. Check for updates, on the About page, installs a new version."
            : null;

    /// <summary>
    /// Whether an update may close Rock Preview now, asked right before its installer starts: the download took a while, and
    /// the user may have come back meanwhile. One the user asked for goes on. One that started by itself never closes a file
    /// operation that is running, and one that started with no window open (<paramref name="background"/>) doesn't close one
    /// opened since; the nightly update of open windows does, as its setting says.
    /// </summary>
    public static bool MayCloseNow(bool unattended, bool background, bool windowOpen, bool fileOperationRunning)
        => !unattended || !fileOperationRunning && !(background && windowOpen);
}
