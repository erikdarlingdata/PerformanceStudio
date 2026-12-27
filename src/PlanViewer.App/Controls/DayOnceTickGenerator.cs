using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ScottPlot;
using ScottPlot.TickGenerators;

namespace PlanViewer.App.Controls;

/// <summary>
/// Date and time ticks that show the date once per day: under the first tick of each day, and the
/// time alone under the others. ScottPlot's generator places the ticks. Its labels carry the date
/// while it does, so the room it leaves for one is room for the longest. Times carry seconds when two
/// ticks fall in the same minute, so that no time repeats within a day.
/// </summary>
internal sealed class DayOnceTickGenerator : IDateTimeTickGenerator
{
    private const string Minutes = "HH:mm";
    private const string Seconds = "HH:mm:ss";
    private const string Date = "\nMM/dd";

    private readonly CultureInfo _culture;
    private readonly DateTimeAutomatic _placed;

    public DayOnceTickGenerator(CultureInfo culture)
    {
        _culture = culture;
        _placed = new DateTimeAutomatic();
    }

    public Tick[] Ticks { get; private set; } = [];

    public int MaxTickCount
    {
        get => _placed.MaxTickCount;
        set => _placed.MaxTickCount = value;
    }

    public void Regenerate(CoordinateRange range, Edge edge, PixelLength size, Paint paint, LabelStyle labelStyle)
    {
        var time = Minutes;
        var placed = Place(time);
        if (RepeatsATime(placed, time))
        {
            // Placed again: the ticks need room for the longer label.
            placed = Place(Seconds);
            // With that room they can fall on whole minutes, which need no seconds.
            if (RepeatsATime(placed, Minutes)) time = Seconds;
        }

        // In time order, and only those in the range: the first of a day is the first one seen.
        var ticks = new List<Tick>(placed.Length);
        DateTime? day = null;
        string? last = null;
        foreach (var tick in placed)
        {
            var at = DateTime.FromOADate(tick.Position);
            var text = at.ToString(time, _culture);
            // Zoomed in to under a second, a tick with the time of the one before it is left out.
            if (tick.IsMajor && at.Date == day && text == last) continue;
            ticks.Add(new Tick(tick.Position, at.Date == day ? text : at.ToString(time + Date, _culture), tick.IsMajor));
            if (!tick.IsMajor) continue;
            day = at.Date;
            last = text;
        }

        Ticks = ticks.ToArray();

        Tick[] Place(string format)
        {
            _placed.LabelFormatter = at => at.ToString(format + Date, _culture);
            _placed.Regenerate(range, edge, size, paint, labelStyle);
            return _placed.Ticks;
        }
    }

    private bool RepeatsATime(Tick[] placed, string format)
    {
        var seen = new HashSet<string>();
        return placed.Where(t => t.IsMajor)
            .Any(t => !seen.Add(DateTime.FromOADate(t.Position).ToString("yyyyMMdd" + format, _culture)));
    }

    public IEnumerable<double> ConvertToCoordinateSpace(IEnumerable<DateTime> dates) =>
        _placed.ConvertToCoordinateSpace(dates);
}
