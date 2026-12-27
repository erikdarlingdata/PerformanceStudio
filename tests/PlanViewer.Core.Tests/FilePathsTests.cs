using System.IO;
using System.Linq;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #1047: whether two spellings of a path are one file is the disk's answer and not the
/// operating system's. Each test asks the temp folder first which kind of disk it is on.
/// </summary>
public class FilePathsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("filepathstest-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Make(string name)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "SELECT 1;");
        return path;
    }

    private bool DiskIgnoresCase()
    {
        Make("probe");
        return File.Exists(Path.Combine(_folder, "PROBE"));
    }

    [Fact]
    public void OnADiskThatIgnoresCaseBothSpellingsAreOneFile()
    {
        Assert.SkipUnless(DiskIgnoresCase(), "this disk keeps case apart");
        var path = Make(Path.Combine("folder", "report.sql"));
        var other = Path.Combine(_folder, "Folder", "Report.sql");

        Assert.True(FilePaths.AreOneEntry(path, other));
        Assert.True(FilePaths.Same(path, other));
        Assert.Contains(other, new[] { path }, FilePaths.Comparer);
    }

    [Fact]
    public void OnADiskThatKeepsCaseTheyAreTwoFilesAndTwoTabs()
    {
        Assert.SkipWhen(DiskIgnoresCase(), "this disk ignores case");
        var path = Make("report.sql");
        var other = Make("Report.sql");
        var inFolder = Make(Path.Combine("folder", "a.sql"));
        var inOther = Make(Path.Combine("Folder", "a.sql"));

        Assert.False(FilePaths.AreOneEntry(path, other));
        Assert.False(FilePaths.AreOneEntry(inFolder, inOther));
        Assert.False(FilePaths.Same(path, other));

        var settings = new AppSettings();
        AppSettingsService.AddRecentPlan(settings, path);
        AppSettingsService.AddRecentPlan(settings, other);
        Assert.Equal([other, path], settings.RecentPlans);

        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.LoadSqlFile(path);
            window.LoadSqlFile(other);

            var open = window.MainTabControl.Items.OfType<TabItem>()
                .Select(tab => (tab.Content as QuerySessionControl)?.SourceFilePath).ToList();
            Assert.Contains(path, open);
            Assert.Contains(other, open);
        });
    }

    [Fact]
    public void AFileThatIsNotThereIsNotTheOtherOne()
    {
        var path = Make("report.sql");

        Assert.False(FilePaths.AreOneEntry(path, Path.Combine(_folder, "missing.sql")));
    }

    /// <summary>An empty entry in the recent list, as an edited settings file can have.</summary>
    [Fact]
    public void APathThatCannotBeAPathEqualsOnlyItself()
    {
        var path = Make("report.sqlplan");
        Assert.True(FilePaths.Same("", ""));
        Assert.False(FilePaths.Same("", path));
        Assert.False(FilePaths.Same(path, "a\0b"));
        Assert.Equal(2, new HashSet<string>(["", path, ""], FilePaths.Comparer).Count);

        var settings = new AppSettings { RecentPlans = [""] };
        AppSettingsService.AddRecentPlan(settings, path);
        Assert.Equal([path, ""], settings.RecentPlans);
        AppSettingsService.RemoveRecentPlan(settings, "");
        Assert.Equal([path], settings.RecentPlans);
    }
}
