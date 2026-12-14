using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A terminal launch can pass a relative path. The tab keeps its path for saving and for the next
/// start, when the working directory can differ, so the tab must store the full path.
/// </summary>
public class RelativeFilePathTests
{
    [Fact]
    public void FullSourcePath_MakesARelativePathFull_AndLeavesAnEmptyOneAlone()
    {
        var relative = Path.Combine("some", "folder", "plan.sqlplan");

        Assert.Equal(Path.GetFullPath(relative), MainWindow.FullSourcePath(relative));
        Assert.True(Path.IsPathFullyQualified(MainWindow.FullSourcePath(relative)));

        // Path.GetFullPath("") throws, so an empty path comes back as it is.
        Assert.Equal("", MainWindow.FullSourcePath(""));
        Assert.Equal("  ", MainWindow.FullSourcePath("  "));
    }

    [Fact]
    public void APlanOpenedWithARelativePath_StoresTheFullPath()
    {
        HeadlessUi.Run(() =>
        {
            var file = CopyOfFixtureNextToTheTests("rel-plan", ".sqlplan",
                Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"));
            try
            {
                var window = new MainWindow();
                window.LoadPlanFile(Path.GetRelativePath(Environment.CurrentDirectory, file));

                var viewer = window.MainTabControl.Items.OfType<TabItem>()
                    .Select(t => t.Content)
                    .OfType<DockPanel>()
                    .SelectMany(d => d.Children.OfType<PlanViewerControl>())
                    .Last();

                Assert.Equal(Path.GetFullPath(file), viewer.SourceFilePath);
            }
            finally
            {
                File.Delete(file);
            }
        });
    }

    [Fact]
    public void AQueryOpenedWithARelativePath_StoresTheFullPath()
    {
        HeadlessUi.Run(() =>
        {
            var file = Path.Combine(AppContext.BaseDirectory, $"rel-query-{Guid.NewGuid():N}.sql");
            File.WriteAllText(file, "SELECT 1;");
            try
            {
                var window = new MainWindow();
                window.LoadSqlFile(Path.GetRelativePath(Environment.CurrentDirectory, file));

                var session = window.MainTabControl.Items.OfType<TabItem>()
                    .Select(t => t.Content)
                    .OfType<QuerySessionControl>()
                    .Last(s => s.SourceFilePath != null);

                Assert.Equal(Path.GetFullPath(file), session.SourceFilePath);
            }
            finally
            {
                File.Delete(file);
            }
        });
    }

    private static string CopyOfFixtureNextToTheTests(string prefix, string extension, string fixture)
    {
        var copy = Path.Combine(AppContext.BaseDirectory, $"{prefix}-{Guid.NewGuid():N}{extension}");
        File.Copy(fixture, copy);
        return copy;
    }
}
