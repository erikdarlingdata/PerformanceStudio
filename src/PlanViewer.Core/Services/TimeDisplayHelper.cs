using System;
using System.Globalization;
using System.Linq;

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
/// data from, not whichever connection the process touched last. One holder for the whole process
/// would let two sessions on servers in different time zones, or one session that reconnected,
/// shift each other's Query Store times by the wrong server's offset.</para>
///
/// <para>Zero until the fetch lands, and zero if it fails, which reads as UTC in Server mode.
/// Readers take the value each time they format a time, so a document opened before the fetch
/// finished picks the real offset up the next time it redraws.</para>
/// </summary>
public sealed class ServerUtcOffset
{
    public int Minutes { get; set; }

    /// <summary>
    /// The server's engine edition, when the connect has already read it with the server's facts.
    /// The time zone query depends on it.
    /// </summary>
    public int? EngineEdition { get; set; }

    /// <summary>
    /// How far the server's clock is ahead of this machine's, measured at the connect. Zero until
    /// the fetch lands, and zero if it fails. It is not measured again, so a clock set on this
    /// machine after the connect counts until the next one.
    /// </summary>
    public TimeSpan ClockAhead { get; set; }

    /// <summary>The time now on the server's clock, in UTC: what "the last 24 hours" counts back from.</summary>
    public DateTime UtcNow => DateTime.UtcNow + ClockAhead;

    /// <summary>
    /// The server's time zone, or null when it is not known. With it each time gets the offset that
    /// was in force then, and not the one in force today (#837).
    /// </summary>
    public TimeZoneInfo? TimeZone { get; set; }

    /// <summary>
    /// Takes the zone the server named, if this machine knows the id and the zone's offset at
    /// <paramref name="utcNow"/> is the offset the server reported (<see cref="Minutes"/>). A zone
    /// with another offset is not that server's zone. Otherwise the holder stays as it is.
    ///
    /// <para>A server can have automatic clock changes turned off, and then keeps one offset all
    /// year. The registry read on versions before SQL Server 2022 sees that, and no zone is taken.
    /// CURRENT_TIMEZONE_ID() does not say, so such a server on a newer version, connected while its
    /// offset is the zone's, takes the zone and shows the other season's times an hour off.</para>
    /// </summary>
    public void UseTimeZone(string? zoneId, DateTime utcNow) =>
        UseTimeZone(zoneId, utcNow, id => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null);

    /// <summary>The same with the lookup passed in, so that a test needs no zone data from the OS.</summary>
    internal void UseTimeZone(string? zoneId, DateTime utcNow, Func<string, TimeZoneInfo?> findZone)
    {
        // A registry string can carry a terminator and whatever followed it.
        var id = zoneId?.Split('\0')[0].Trim();
        if (id == null || !IsZoneId(id) || findZone(id) is not { } zone)
            return;

        var now = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
        if (zone.GetUtcOffset(now).TotalMinutes == Minutes)
            TimeZone = zone;
    }

    /// <summary>
    /// Windows zone ids are letters, digits, spaces and <c>. + - ( )</c>, and start with a letter or a
    /// digit. The cap is 64 characters, well above any of them. The id is the server's reply, and off Windows
    /// the lookup reads it as a name under the zone data folder, so anything that could be read as a
    /// path is turned away first.
    /// </summary>
    private static bool IsZoneId(string id) =>
        id.Length is > 0 and <= 64
        && char.IsAsciiLetterOrDigit(id[0])
        && !id.Contains("..", StringComparison.Ordinal)
        && id.All(c => char.IsAsciiLetterOrDigit(c) || " .+-()".Contains(c));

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
        /* A year-first pattern is ISO style and reads the same everywhere. A short one, such as an
           axis label's MM/dd, follows the user's culture. */
        var culture = format.StartsWith("yyyy-", StringComparison.Ordinal) ? CultureInfo.InvariantCulture : Culture;
        return ConvertForDisplay(utcTime, server).ToString(format, culture);
    }

    private static Tuple<CultureInfo, CultureInfo>? _gregorian;

    /// <summary>
    /// What a short date label (an axis, a tooltip) or a culture's own standard pattern is written
    /// with: the user's culture, with the Gregorian calendar. Some cultures default to another one
    /// (Thai, Persian, Umm al-Qura), which showed 2026 as 2569, or as another month and day
    /// altogether. The separators and the culture's own patterns stay. A year-first pattern
    /// (yyyy-MM-dd HH:mm) and a date a program reads take <see cref="CultureInfo.InvariantCulture"/>.
    /// </summary>
    public static CultureInfo Culture
    {
        get
        {
            var current = CultureInfo.CurrentCulture;
            if (current.DateTimeFormat.Calendar is GregorianCalendar)
                return current;

            var cached = _gregorian;
            if (cached == null || !ReferenceEquals(cached.Item1, current))
                _gregorian = cached = Tuple.Create(current, WithGregorianCalendar(current));
            return cached.Item2;
        }
    }

    private static CultureInfo WithGregorianCalendar(CultureInfo culture)
    {
        var calendar = culture.OptionalCalendars.OfType<GregorianCalendar>().FirstOrDefault();
        if (calendar == null)
            return CultureInfo.InvariantCulture;

        var copy = (CultureInfo)culture.Clone();
        copy.DateTimeFormat.Calendar = calendar;
        return copy;
    }

    public static string Suffix => Current switch
    {
        TimeDisplayMode.Local => "",
        TimeDisplayMode.Utc => " (UTC)",
        TimeDisplayMode.Server => " (Server)",
        _ => ""
    };
}
