using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The History table's headers, measured in Inter, the font the app runs in: the headless default
/// font is one em per character, which says nothing about where a real header is cut. The room is
/// what the header's own template leaves beside its padding and the place it keeps for the sort arrow.
/// </summary>
public class QueryStoreHistoryHeaderWidthTests
{
    [Fact]
    public void EveryHeaderFitsItsColumnBesideTheSortArrow()
    {
        HeadlessUi.Run(() =>
        {
            var history = new QueryStoreHistoryControl(connectionString: "", queryHash: "0xABC",
                queryText: "select 1;", database: "master", serverOffset: new ServerUtcOffset());
            // Wide enough that the grid builds every column's header.
            var window = new Window { Width = 4000, Height = 900, Content = history };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var headers = history.FindControl<DataGrid>("HistoryDataGrid")!
                    .GetVisualDescendants().OfType<DataGridColumnHeader>()
                    .Where(h => h.Content is string { Length: > 0 })
                    .ToList();
                Assert.Equal(20, headers.Count);

                // The arrow up on every header, as on a column the user has sorted by.
                foreach (var header in headers)
                    ((IPseudoClasses)header.Classes).Set(":sortdescending", true);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.All(headers, h => Assert.True(
                    h.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "SortIcon").IsVisible));

                var inter = new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter");
                var left = new List<(string Header, double Room)>();
                foreach (var header in headers)
                {
                    var room = header.GetVisualDescendants().OfType<ContentPresenter>().First().Bounds.Width;
                    var text = new TextBlock
                    {
                        Text = (string)header.Content!,
                        FontFamily = inter,
                        FontSize = header.FontSize,
                        FontWeight = header.FontWeight,
                    };
                    text.Measure(Size.Infinity);
                    var needed = text.DesiredSize.Width;
                    // Inter is narrower than an em a character. This would be the stand-in font.
                    Assert.True(needed < header.FontSize * text.Text.Length * 0.8, $"{text.Text}: not measured in Inter");

                    left.Add((text.Text, room - needed));
                }

                Assert.True(left.All(h => h.Room >= 0), "Room left per header, tightest first: "
                    + string.Join(", ", left.OrderBy(h => h.Room).Select(h => $"{h.Header} {h.Room:0.#}")));
            }
            finally
            {
                history.CancelFetch();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
