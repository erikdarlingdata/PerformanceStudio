using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The History's range pair, the look of a selected control, and the names on the buttons. A
/// selection changes colour, ground and border, never weight, so nothing moves when it changes.
/// </summary>
public class UiButtonsAndSelectionTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    [Fact]
    public void TheSelectedRangeCanBeReadUnderThePointer() => OnHistory((history, window) =>
    {
        var selected = history.FindControl<Button>("FullHistoryButton")!;

        window.MouseMove(selected.TranslatePoint(
            new Point(selected.Bounds.Width / 2, selected.Bounds.Height / 2), window)!.Value);
        Settle();
        Assert.True(selected.IsPointerOver);

        var bar = ((ISolidColorBrush)Application.Current!.FindResource("BackgroundDarkBrush")!).Color;
        var ground = Over((ISolidColorBrush)selected.GetVisualDescendants().OfType<Border>()
            .First(b => b.Name == "PART_Border").Background!, bar);
        var label = Over((ISolidColorBrush)selected.GetVisualDescendants().OfType<TextBlock>()
            .Single().Foreground!, ground);

        var contrast = Contrast(label, ground);
        Assert.True(contrast >= 4.5, $"label {label} on {ground} is {contrast:F1} to 1");
    });

    [Fact]
    public void ARangeSegmentIsAsWideSelectedAsNot() => OnHistory((history, _) =>
    {
        var range = history.FindControl<Button>("RangePeriodButton")!;
        var full = history.FindControl<RadioButton>("FullHistoryButton")!;
        var (rangeUnselected, fullSelected) = (range.Bounds.Width, full.Bounds.Width);

        ((RadioButton)range).IsChecked = true;
        Settle();

        Assert.False(full.IsChecked);
        Assert.Equal(rangeUnselected, range.Bounds.Width);
        Assert.Equal(fullSelected, full.Bounds.Width);
        Assert.Equal(FontWeight.Normal, range.FontWeight);
    });

    [Fact]
    public void ALatchedButtonIsAsWideAsItWas() => HeadlessUi.Run(() =>
    {
        var button = new Button
        {
            Content = "Query Store",
            Theme = (ControlTheme)Application.Current!.FindResource("AppButton")!,
        };
        var window = new Window
        {
            Content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { button } },
            FontFamily = new FontFamily(AppFont),
        };
        window.Show();
        try
        {
            Settle();
            var width = button.Bounds.Width;

            button.Classes.Add("on");
            Settle();

            Assert.Equal(width, button.Bounds.Width);
            Assert.Equal(FontWeight.Normal, button.FontWeight);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>A real click: the pair changes over, and a load that fails at once puts it back.</summary>
    [Fact]
    public void AClickOnTheOtherRangeLoadsItAndAClickOnTheSelectedOneDoesNot() => OnHistory((history, window) =>
    {
        var asked = 0;
        history.HistoryFetcher = _ =>
        {
            asked++;
            return Task.FromException<List<QueryStoreHistoryRow>>(new System.InvalidOperationException("Timeout expired."));
        };
        var range = history.FindControl<RadioButton>("RangePeriodButton")!;
        var full = history.FindControl<RadioButton>("FullHistoryButton")!;

        Click(window, full);
        Assert.Equal(0, asked);

        Click(window, range);
        Assert.Equal(1, asked);
        Assert.True(full.IsChecked);
        Assert.False(range.IsChecked);

        Click(window, range);
        Assert.Equal(2, asked);
    });

    [Fact]
    public void AHistoryWithASlicerRangeStartsOnItAndLoadsNothingForTheChoice() => HeadlessUi.Run(() =>
    {
        var asked = 0;
        var start = new System.DateTime(2026, 1, 1, 0, 0, 0, System.DateTimeKind.Utc);
        var history = new QueryStoreHistoryControl("", "0x1", "select 1;", "master", new ServerUtcOffset(),
            slicerStartUtc: start, slicerEndUtc: start.AddHours(1))
        {
            HistoryFetcher = _ =>
            {
                asked++;
                return Task.FromResult(new List<QueryStoreHistoryRow>());
            },
        };
        Settle();

        Assert.True(history.FindControl<RadioButton>("RangePeriodButton")!.IsChecked);
        Assert.False(history.FindControl<RadioButton>("FullHistoryButton")!.IsChecked);
        Assert.Equal(0, asked);
    });

    /// <summary>The range label is in the body font, and a drag changes its digits.</summary>
    [Fact]
    public void TheSlicersRangeLabelKeepsItsWidthWhateverTheDigits() => HeadlessUi.Run(() =>
    {
        var slicer = new TimeRangeSlicerControl();
        var window = new Window { Content = slicer, Width = 1600, Height = 300, FontFamily = new FontFamily(AppFont) };
        window.Show();
        try
        {
            var label = slicer.FindControl<TextBlock>("RangeLabel")!;
            double Width(string text)
            {
                label.Text = text;
                Settle();
                return label.DesiredSize.Width;
            }

            var ones = Width("2026-11-11 11:11 → 2026-11-11 11:11  (11h)");
            Assert.True(ones > 0);
            Assert.Equal(ones, Width("2026-00-00 00:00 → 2026-00-00 00:00  (00h)"), 0.5);
            Assert.Equal(ones, Width("2088-08-08 08:48 → 2099-09-09 19:39  (88h)"), 0.5);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void TheSettingsButtonSaysWhatItSaves() => HeadlessUi.Run(() =>
        Assert.Equal("Save Settings",
            new SettingsWindow(new AppSettings()).FindControl<Button>("SaveButton")!.Content));

    /// <summary>A History with no slicer range, so Full History is selected.</summary>
    private static void OnHistory(System.Action<QueryStoreHistoryControl, Window> test) => HeadlessUi.Run(() =>
    {
        var history = new QueryStoreHistoryControl("", "0x1", "select 1;", "master", new ServerUtcOffset())
        {
            HistoryFetcher = _ => Task.FromResult(new List<QueryStoreHistoryRow>()),
        };
        var window = new Window { Content = history, Width = 1200, Height = 900, FontFamily = new FontFamily(AppFont) };
        window.Show();
        try
        {
            Settle();
            test(history, window);
        }
        finally
        {
            window.Close();
            Settle();
        }
    });

    private static void Click(Window window, Control control)
    {
        var at = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, Avalonia.Input.MouseButton.Left);
        window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        Settle();
    }

    private static void Settle()
    {
        for (var i = 0; i < 10; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private static Color Over(ISolidColorBrush brush, Color under)
    {
        var alpha = brush.Color.A / 255.0 * brush.Opacity;
        byte Mix(byte top, byte bottom) => (byte)System.Math.Round(top * alpha + bottom * (1 - alpha));
        return Color.FromRgb(Mix(brush.Color.R, under.R), Mix(brush.Color.G, under.G), Mix(brush.Color.B, under.B));
    }

    private static double Contrast(Color one, Color other)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : System.Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        static double Light(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

        var (a, b) = (Light(one), Light(other));
        return (System.Math.Max(a, b) + 0.05) / (System.Math.Min(a, b) + 0.05);
    }
}
