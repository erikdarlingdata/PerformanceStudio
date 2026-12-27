using System.IO;
using System.Linq;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The SSMS extension hands a plan to the app as a temp file that it names, holding
/// the query text and any parameter values. The app deletes that file once it has read it and
/// treats the tab like a pasted plan: no file behind it, not on the recent list, not restored
/// at the next start. A file of the user's own is never deleted.
/// </summary>
public class SsmsHandoffTests
{
    [Fact]
    public void APlanFromSsmsIsDeletedOnceReadAndNotRemembered()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the SSMS extension runs only on Windows");

        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), PlanViewer.Ssms.HandoffFileName.Create());
            File.Copy(PlanPath("key_lookup_plan.sqlplan"), path);
            try
            {
                var window = new MainWindow();
                window.LoadPlanFile(path);

                Assert.False(File.Exists(path), "the handoff file is deleted once read");
                var viewer = OpenedViewer(window);
                Assert.Null(viewer.SourceFilePath);
                Assert.DoesNotContain(path, window.RecentPlans);
                Assert.DoesNotContain(path, window.CollectOpenTabEntries());
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    /// <summary>#1049: a plan the user saved in the temp folder under a name of their own stays.</summary>
    [Theory]
    [InlineData("before")]
    [InlineData("baseline")]
    [InlineData("version2")]
    [InlineData("q1report")]
    [InlineData("20250304_101530")]
    [InlineData("before_and_after")]
    [InlineData("20250304")]
    [InlineData("ab12cd34 (2)")]
    public void AUsersOwnPlanInTheTempFolderIsKept(string name)
    {
        HeadlessUi.Run(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"ssms_plan_{name}.sqlplan");
            Assert.False(File.Exists(path), "a file of this name is in the temp folder already");
            File.Copy(PlanPath("key_lookup_plan.sqlplan"), path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
            try
            {
                var window = new MainWindow();
                window.LoadPlanFile(path);

                Assert.True(File.Exists(path));
                Assert.Equal(path, OpenedViewer(window).SourceFilePath);
            }
            finally
            {
                var settings = AppSettingsService.Load();
                AppSettingsService.RemoveRecentPlan(settings, path);
                AppSettingsService.Save(settings);
                File.Delete(path);
            }
        });
    }

    /// <summary>The names themselves, on every platform.</summary>
    [Theory]
    [InlineData("q1report")]
    [InlineData("20250304_101530")]
    [InlineData("baseline")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    public void ANameAUserCanTypeIsNotTheExtensionsOwn(string name)
    {
        Assert.False(PlanViewer.Ssms.HandoffFileName.IsMatch($"ssms_plan_{name}.sqlplan"));
        Assert.True(PlanViewer.Ssms.HandoffFileName.IsMatch(PlanViewer.Ssms.HandoffFileName.Create()));
    }

    /// <summary>An extension of an earlier release beside this app: its file is seconds old.</summary>
    [Theory]
    [InlineData("ab12cd34", 0, true)]
    [InlineData("20250304_101530", 0, true)]
    [InlineData("ab12cd34", 2, false)]
    [InlineData("20250304_101530", 2, false)]
    [InlineData("0123456789abcdef0123456789abcdef", 2, true)]
    [InlineData("baseline", 0, false)]
    public void AnEarlierReleasesNameCountsOnlyWhileTheFileIsNew(string name, int hoursOld, bool expected)
    {
        var now = DateTime.UtcNow;
        Assert.Equal(expected, PlanViewer.Ssms.HandoffFileName.IsHandoff(
            $"ssms_plan_{name}.sqlplan", now.AddHours(-hoursOld), now));
    }

    [Fact]
    public void AFileWithTheSameNameOutsideTheTempFolderIsKept()
    {
        HeadlessUi.Run(() =>
        {
            var folder = Directory.CreateTempSubdirectory("ssms-handoff-test-");
            var path = Path.Combine(folder.FullName, "ssms_plan_mine.sqlplan");
            File.Copy(PlanPath("key_lookup_plan.sqlplan"), path);
            try
            {
                var window = new MainWindow();
                window.LoadPlanFile(path);

                Assert.True(File.Exists(path));
                var viewer = OpenedViewer(window);
                Assert.Equal(path, viewer.SourceFilePath);
                Assert.Contains(path, window.RecentPlans);
                Assert.Contains(path, window.CollectOpenTabEntries());
            }
            finally
            {
                var settings = AppSettingsService.Load();
                AppSettingsService.RemoveRecentPlan(settings, path);
                AppSettingsService.Save(settings);
                folder.Delete(recursive: true);
            }
        });
    }

    [Fact]
    public void OnlyTheExtensionsFileNameDirectlyInTheTempFolderCounts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the SSMS extension runs only on Windows");
        var temp = Path.GetTempPath();
        var name = PlanViewer.Ssms.HandoffFileName.Create();

        Assert.True(MainWindow.IsSsmsHandoffFile(Path.Combine(temp, name)));
        Assert.False(MainWindow.IsSsmsHandoffFile(Path.Combine(temp, "sub", name)));
        Assert.False(MainWindow.IsSsmsHandoffFile(Path.Combine(temp, "my_plan.sqlplan")));
        Assert.False(MainWindow.IsSsmsHandoffFile(Path.Combine(temp, Path.ChangeExtension(name, ".sql"))));
        Assert.False(MainWindow.IsSsmsHandoffFile(Path.Combine(@"C:\Plans", name)));
    }

    [Fact]
    public void OffWindowsNoFileCounts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "pins the contract where the extension never runs");

        Assert.False(MainWindow.IsSsmsHandoffFile(
            Path.Combine(Path.GetTempPath(), PlanViewer.Ssms.HandoffFileName.Create())));
    }

    private static string PlanPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Plans", name);

    /// <summary>The viewer in the tab that LoadPlanFile just opened and selected.</summary>
    private static PlanViewerControl OpenedViewer(MainWindow window)
    {
        var tab = Assert.IsType<TabItem>(window.MainTabControl.SelectedItem);
        var dock = Assert.IsType<DockPanel>(tab.Content);
        return Assert.Single(dock.Children.OfType<PlanViewerControl>());
    }
}
