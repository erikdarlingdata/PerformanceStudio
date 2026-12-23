using System;
using System.Collections.Generic;
using System.Globalization;
using ScottPlot;
using ScottPlot.TickGenerators;

namespace PlanViewer.App.Controls;

/// <summary>
/// Date and time ticks that show the date once per day: under the first tick of each day, and the
/// time alone under the others. ScottPlot's generator places the ticks. Its labels carry the date
/// while it does, so the room it leaves for one is room for the longest.
/// </summary>
internal sealed class DayOnceTickGenerator : IDateTimeTickGenerator
{
    private const string TimeAndDate = "HH:mm\nMM/dd";

    private readonly CultureInfo _culture;
    private readonly DateTimeAutomatic _placed;

    public DayOnceTickGenerator(CultureInfo culture)
    {
        _culture = culture;
        _placed = new DateTimeAutomatic { LabelFormatter = at => at.ToString(TimeAndDate, culture) };
    }

    public Tick[] Ticks { get; private set; } = [];

    public int MaxTickCount
    {
        get => _placed.MaxTickCount;
        set => _placed.MaxTickCount = value;
    }

    public void Regenerate(CoordinateRange range, Edge edge, PixelLength size, Paint paint, LabelStyle labelStyle)
    {
        _placed.Regenerate(range, edge, size, paint, labelStyle);

        // In time order, and only those in the range: the first of a day is the first one seen.
        var placed = _placed.Ticks;
        var ticks = new Tick[placed.Length];
        DateTime? day = null;
        for (var i = 0; i < placed.Length; i++)
        {
            var at = DateTime.FromOADate(placed[i].Position);
            ticks[i] = new Tick(placed[i].Position, at.ToString(at.Date == day ? "HH:mm" : TimeAndDate, _culture), placed[i].IsMajor);
            day = at.Date;
        }

        Ticks = ticks;
    }

    public IEnumerable<double> ConvertToCoordinateSpace(IEnumerable<DateTime> dates) =>
        _placed.ConvertToCoordinateSpace(dates);
}
