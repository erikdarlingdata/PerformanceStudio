using System.Collections;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Settings, Script Options: the Setting column was a 2-star column, and the two longest names
/// ("New Line Before Close/Open Parenthesis In Multiline List") ran past it and were cut
/// mid-word with no ellipsis. The column now sizes to its longest label.
///
/// <para>Headless text is one em wide per character (see <see cref="HeadlessUi"/>), wider than
/// any real font, so the check is not "does it fit in the default 820 DIP". It is that, in a
/// window wide enough, the column is at least as wide as the label measured on its own, which is
/// true for a column sized to its content and false for a star column that took a share of the
/// grid.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class SettingsScriptOptionsLabelsTests
{
    private static readonly string[] LongLabels =
    [
        "New Line Before Close Parenthesis In Multiline List",
        "New Line Before Open Parenthesis In Multiline List",
    ];

    private static DataGrid OpenScriptOptions(out SettingsWindow window)
    {
        AppSettingsService.RedirectStorageForTestHost(HeadlessUi.SettingsRedirectRoot);
        /* Wide enough for the longest label at headless's one-em-per-character text, so the
           column is free to size to it; at the default 820 no layout fits that text. */
        var w = new SettingsWindow(new AppSettings()) { Width = 1500 };
        window = w;
        w.Show();
        Dispatcher.UIThread.RunJobs();
        w.FindControl<ListBox>("SectionList")!.SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        w.UpdateLayout();
        return w.GetVisualDescendants().OfType<DataGrid>().Single();
    }

    [Fact]
    public void TheSettingColumnIsAsWideAsItsLongestLabel()
    {
        HeadlessUi.Run(() =>
        {
            var grid = OpenScriptOptions(out _);
            var column = grid.Columns.Single(c => c.Header as string == "Setting");

            foreach (var label in LongLabels)
            {
                var cell = grid.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Text == label);
                Assert.True(cell != null, $"'{label}' should be on screen");

                var alone = new TextBlock { Text = label, FontSize = cell!.FontSize, FontFamily = cell.FontFamily };
                alone.Measure(Size.Infinity);

                Assert.True(column.ActualWidth >= alone.DesiredSize.Width,
                    $"Setting column is {column.ActualWidth} wide, '{label}' needs {alone.DesiredSize.Width}; "
                    + $"columns {string.Join("/", grid.Columns.Select(c => c.ActualWidth))}, grid {grid.Bounds.Width}, "
                    + $"cell {cell.Bounds.Width} desired {cell.DesiredSize.Width}, fontsize {cell.FontSize}");
                Assert.Equal(label, ToolTip.GetTip(cell));
            }
        });
    }

    [Fact]
    public void IncludeSemicolonsIsNotOffered()
    {
        HeadlessUi.Run(() =>
        {
            var grid = OpenScriptOptions(out _);
            var names = ((IEnumerable)grid.ItemsSource!).Cast<FormatOptionRow>().Select(r => r.Name).ToList();

            Assert.NotEmpty(names);
            Assert.DoesNotContain("Include Semicolons", names);
        });
    }
}
