using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading; // Dispatcher.UIThread.RunJobs, see HeadlessUi's class doc for why
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Every number box shows its longest value whole, in the app's own font, and Indentation Size
/// sits centred in its row and shows its number while its note of the limits is up, in a row that
/// keeps its height.
/// </summary>
[Collection("SettingsFileStore serial")]
public class NumberBoxWidthTests
{
    private const string AppFont = "avares://Avalonia.Fonts.Inter/Assets#Inter";

    [Theory]
    [InlineData(0, 820, 620)]
    [InlineData(0, 700, 480)]
    [InlineData(1, 820, 620)]
    [InlineData(1, 700, 480)]
    [InlineData(2, 820, 620)]
    [InlineData(2, 700, 480)]
    [InlineData(3, 820, 620)]
    [InlineData(3, 700, 480)]
    public void EverySettingsNumberBoxShowsItsLongestValue(int section, double width, double height)
    {
        WithSettings(section, width, height, window =>
        {
            var boxes = window.GetVisualDescendants().OfType<NumericUpDown>().ToList();
            Assert.NotEmpty(boxes);
            foreach (var box in boxes)
            {
                box.Value = box.Maximum;
                Settle(window);
                AssertShowsWhole(box, $"section {section}, up to {box.Maximum}");
            }
        });
    }

    [Theory]
    [InlineData(620, 380)]
    [InlineData(1600, 900)]
    public void EveryQueryStoreGridNumberBoxShowsItsLongestValue(double width, double height)
    {
        HeadlessUi.Run(() =>
        {
            var grid = new QueryStoreGridControl(
                new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
                new NoCredentials(), new ServerUtcOffset(), initialDatabase: "A", databases: ["A"]);
            var window = new Window { Content = grid, Width = width, Height = height, FontFamily = new FontFamily(AppFont) };
            window.Show();
            try
            {
                grid.FindControl<Expander>("ServerFilterExpander")!.IsExpanded = true;
                // Top N takes what Settings allows for it, and the thresholds have no maximum:
                // ten digits is room for any count or time in milliseconds that a user would ask for.
                var longest = new (string Name, decimal Value)[]
                {
                    ("TopNBox", 200), ("MinExecBox", int.MaxValue),
                    ("MinCpuBox", int.MaxValue), ("MinDurBox", int.MaxValue),
                };
                foreach (var (name, value) in longest)
                {
                    var box = grid.FindControl<NumericUpDown>(name)!;
                    box.Value = value;
                    Settle(window);
                    Assert.Equal(value, box.Value);
                    AssertShowsWhole(box, name);
                }
            }
            finally
            {
                grid.CancelFetch();
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(820, 620)]
    [InlineData(700, 480)]
    public void IndentationSizeShowsItsNumberWhileItsNoteShows(double width, double height)
    {
        WithSettings(2, width, height, window =>
        {
            var box = window.GetVisualDescendants().OfType<NumericUpDown>().Single();
            var row = box.FindAncestorOfType<DataGridRow>()!;
            var height = row.Bounds.Height;
            // No line is kept for the note: the box is in the middle of its row.
            var middle = box.TranslatePoint(new Point(0, box.Bounds.Height / 2), row)!.Value.Y;
            Assert.InRange(middle, height / 2 - 1.5, height / 2 + 1.5);
            Assert.Null(ToolTip.GetTip(box));
            var text = box.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.True(text.Focus());
            Settle(window);

            text.Text = "999";
            Settle(window);
            var note = (TextBlock)((ToolTip)ToolTip.GetTip(box)!).Content!;
            Assert.True(ToolTip.GetIsOpen(box));
            Assert.True(note.IsVisible);
            Assert.Same(box.FindResource("ErrorBrush"), box.BorderBrush);
            Assert.Equal(height, row.Bounds.Height);
            AssertShowsWhole(box, "while typing");
            AssertNoteWhole(box, note);

            Assert.True(window.FindControl<Button>("CancelButton")!.Focus());
            Settle(window);
            Assert.True(ToolTip.GetIsOpen(box));
            Assert.True(note.IsVisible);
            Assert.Equal("16", box.Text);
            Assert.Equal(height, row.Bounds.Height);
            AssertShowsWhole(box, "after leaving");
            AssertNoteWhole(box, note);

            // A click elsewhere takes the floating note down, and the red border stays.
            window.MouseDown(new Point(2, 2), MouseButton.Left);
            window.MouseUp(new Point(2, 2), MouseButton.Left);
            Settle(window);
            Assert.False(ToolTip.GetIsOpen(box));
            Assert.Same(box.FindResource("ErrorBrush"), box.BorderBrush);
        });
    }

    /// <summary>
    /// The click that leaves the box closes the tooltip before the number changes, and the note has to
    /// be there to explain the new number.
    /// </summary>
    [Theory]
    [InlineData("99", "16")]
    [InlineData("-5", "0")]
    public void AClickThatLeavesIndentationSizeKeepsTheNoteUp(string typed, string kept)
    {
        WithSettings(2, 820, 620, window =>
        {
            var box = window.GetVisualDescendants().OfType<NumericUpDown>().Single();
            var text = box.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.True(text.Focus());
            Settle(window);
            text.Text = typed;
            Settle(window);

            // The lowest switch in view, clear of the tooltip, which floats over the row under the box.
            var other = window.GetVisualDescendants().OfType<ToggleSwitch>()
                .Where(t => t.IsEffectivelyVisible && Shown(t).Size == t.Bounds.Size)
                .MaxBy(t => Shown(t).Y)!;
            var at = other.TranslatePoint(new Point(other.Bounds.Width / 2, other.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Settle(window);

            Assert.False(box.IsKeyboardFocusWithin);
            Assert.Equal(kept, box.Text);
            Assert.True(ToolTip.GetIsOpen(box));
            Assert.Same(box.FindResource("ErrorBrush"), box.BorderBrush);
        });
    }

    private static void WithSettings(int section, double width, double height, Action<SettingsWindow> body)
    {
        HeadlessUi.Run(() =>
        {
            var window = new SettingsWindow(AppSettingsService.Load())
            {
                Width = width, Height = height, FontFamily = new FontFamily(AppFont),
            };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.FindControl<ListBox>("SectionList")!.SelectedIndex = section;
                Settle(window);
                body(window);
            }
            finally
            {
                typeof(SettingsWindow)
                    .GetField("_isDirty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(window, false);
                window.Close();
            }
        });
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    /// <summary>The part of <paramref name="visual"/> that no clipping ancestor cuts off, in the window.</summary>
    private static Rect Shown(Visual visual)
    {
        var root = (Visual)TopLevel.GetTopLevel(visual)!;
        var shown = new Rect(visual.TranslatePoint(default, root)!.Value, visual.Bounds.Size);
        foreach (var ancestor in visual.GetVisualAncestors().Where(a => a.ClipToBounds))
            shown = shown.Intersect(new Rect(ancestor.TranslatePoint(default, root)!.Value, ancestor.Bounds.Size));
        return shown;
    }

    private static void AssertShowsWhole(NumericUpDown box, string where)
    {
        // A box below the fold of its section is scrolled to first.
        box.BringIntoView();
        Settle((Window)TopLevel.GetTopLevel(box)!);
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().Single();
        var room = Shown(presenter.FindAncestorOfType<ScrollViewer>()!).Width;
        var needed = presenter.TextLayout.WidthIncludingTrailingWhitespace;
        Assert.True(needed <= room, $"{where}: '{box.Text}' needs {needed:0.#} and has {room:0.#} (box {box.Bounds.Width:0.#})");
    }

    private static void AssertNoteWhole(NumericUpDown box, TextBlock note)
    {
        var shown = Shown(note);
        var needed = note.TextLayout.Width;
        Assert.True(shown.Width >= needed && shown.Height >= note.TextLayout.Height,
            $"the note needs {needed:0.#} x {note.TextLayout.Height:0.#} and has {shown.Width:0.#} x {shown.Height:0.#}");
        Assert.True(shown.Y >= Shown(box).Bottom - 0.5, "the note is under the box");
    }

    private sealed class NoCredentials : ICredentialService
    {
        public bool SaveCredential(string serverId, string username, string password) => false;
        public (string Username, string Password)? GetCredential(string serverId) => null;
        public bool DeleteCredential(string serverId) => false;
        public bool CredentialExists(string serverId) => false;
        public bool UpdateCredential(string serverId, string username, string password) => false;
    }
}
