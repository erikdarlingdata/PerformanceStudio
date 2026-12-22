using System;

namespace PlanViewer.Core.Services;

public enum TimeDisplayMode
{
    Local,
    Utc,
    Server
}

/// <summary>
/// One connection's way from UTC to its server's local time (E5): the server's time zone when it
/// is known, and otherwise its offset in minutes at the time of the connect, used for every time.
///
/// <para>Each connect makes a new one, and every document opened on that connection keeps it. That
/// is the point of it being an object rather than a number: the offset is fetched a moment after
/// the connect lands, and the documents that read it must be reading the connection they got their
/// data from, not whichever connection the process touched last. It used to be a process-wide
/// static, so two sessions on servers in different time zones — or one session that reconnected —
/// shifted each other's Query Store times by the wrong server's offset.</para>
///
/// <para>Zero until the fetch lands, and zero if it fails, which reads as UTC in Server mode.
/// Readers take the value each time they format a time, so a document opened before the fetch
/// finished picks the real offset up the next time it redraws.</para>
/// </summary>
public sealed class ServerUtcOffset
{
    public int Minutes { get; set; }

    /// <summary>
    /// The server's time zone, or null when it is not known. With it each time gets the offset that
    /// was in force then, and not the one in force today (#837).
    /// </summary>
    public TimeZoneInfo? TimeZone { get; set; }

    /// <summary>
    /// Takes the zone the server named, if this machine knows the id and the zone's offset at
    /// <paramref name="utcNow"/> is the offset the server reported (<see cref="Minutes"/>). A zone
    /// with another offset is not that server's zone. Otherwise the holder stays as it is.
    /// </summary>
    public void UseTimeZone(string? zoneId, DateTime utcNow)
    {
        // A registry string can carry a terminator and whatever followed it.
        var id = zoneId?.Split('\0')[0].Trim();
        if (string.IsNullOrEmpty(id) || !TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
            return;

        var now = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
        if (zone.GetUtcOffset(now).TotalMinutes == Minutes)
            TimeZone = zone;
    }

    /// <summary>A UTC time as the server's clock showed it.</summary>
    public DateTime ToServerTime(DateTime utcTime)
    {
        if (TimeZone is not { } zone)
            return utcTime.AddMinutes(Minutes);

        var wall = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc), zone);
        return DateTime.SpecifyKind(wall, utcTime.Kind);
    }

    /// <summary>
    /// A time on the server's clock back to UTC. A clock change makes some times happen twice and
    /// some never. Both are read with the zone's standard offset (what
    /// <see cref="TimeZoneInfo.GetUtcOffset(DateTime)"/> gives for them), so neither throws.
    /// </summary>
    public DateTime ToUtc(DateTime serverTime)
    {
        if (TimeZone is not { } zone)
            return DateTime.SpecifyKind(serverTime.AddMinutes(-Minutes), DateTimeKind.Utc);

        var wall = DateTime.SpecifyKind(serverTime, DateTimeKind.Unspecified);
        return DateTime.SpecifyKind(wall - zone.GetUtcOffset(wall), DateTimeKind.Utc);
    }
}

public static class TimeDisplayHelper
{
    private static TimeDisplayMode _current = TimeDisplayMode.Local;

    /// <summary>
    /// The user's display preference. Global on purpose: it is one setting, not something a
    /// connection owns. The offset Server mode needs is not global, and is passed in by whoever
    /// is formatting the time (see <see cref="ServerUtcOffset"/>).
    /// </summary>
    public static TimeDisplayMode Current
    {
        get => _current;
        set
        {
            if (_current == value)
                return;

            _current = value;
            Version++;
            CurrentChanged?.Invoke();
        }
    }

    /// <summary>
    /// Counts the changes to <see cref="Current"/>. A view that was not listening while it was off
    /// screen compares this with the count it last drew at.
    /// </summary>
    public static int Version { get; private set; }

    /// <summary>
    /// Raised when <see cref="Current"/> changes, on the thread that changed it. It is static, so
    /// a subscriber must unsubscribe when it goes off screen or it is never collected.
    /// </summary>
    public static event Action? CurrentChanged;

    public static DateTime ConvertForDisplay(DateTime utcTime, ServerUtcOffset? server)
    {
        return ConvertForDisplay(utcTime, Current, server);
    }

    /// <param name="server">The connection's holder. Null reads as UTC in Server mode.</param>
    public static DateTime ConvertForDisplay(DateTime utcTime, TimeDisplayMode mode, ServerUtcOffset? server)
    {
        return mode switch
        {
            TimeDisplayMode.Local => utcTime.ToLocalTime(),
            TimeDisplayMode.Utc => DateTime.SpecifyKind(utcTime, DateTimeKind.Utc),
            TimeDisplayMode.Server => server?.ToServerTime(utcTime) ?? utcTime,
            _ => utcTime.ToLocalTime()
        };
    }

    public static string FormatForDisplay(DateTime utcTime, ServerUtcOffset? server, string format = "yyyy-MM-dd HH:mm")
    {
        return ConvertForDisplay(utcTime, server).ToString(format);
    }

    public static string Suffix => Current switch
    {
        TimeDisplayMode.Local => "",
        TimeDisplayMode.Utc => " (UTC)",
        TimeDisplayMode.Server => " (Server)",
        _ => ""
    };
}
