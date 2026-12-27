using System.IO;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The sweep at startup of what a crash in the middle of a settings save left (#1047).</summary>
public class StrandedStagingFileTests
{
    [Fact]
    public void TheStartupSweepCoversTheFoldersOfTheSettingsFiles()
    {
        HeadlessUi.Run(() =>
        {
            string[] files = [AppSettingsService.SettingsFilePath, SettingsFile.Path, ConnectionStore.ConfigFilePath];
            foreach (var file in files)
            {
                var folder = Path.GetDirectoryName(file)!;
                Directory.CreateDirectory(folder);
                var stranded = Old(Path.Combine(folder, StagingName()));
                var ofAnEarlierRelease = Old(file + ".tmp");
                var recent = Path.Combine(folder, StagingName());
                File.WriteAllText(recent, "x");
                try
                {
                    ScratchBufferStore.SweepAllExcept([]);

                    Assert.False(File.Exists(stranded), stranded);
                    Assert.False(File.Exists(ofAnEarlierRelease), ofAnEarlierRelease);
                    Assert.True(File.Exists(recent), recent);
                }
                finally
                {
                    File.Delete(stranded);
                    File.Delete(ofAnEarlierRelease);
                    File.Delete(recent);
                }
            }
        });
    }

    /// <summary>An earlier release wrote its <c>.tmp</c> beside the file that a link leads to.</summary>
    [Fact]
    public void TheTmpOfAnEarlierReleaseIsFoundBesideTheLinkTarget()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a link needs a privilege on Windows");

        var root = Directory.CreateTempSubdirectory("planview-link-");
        try
        {
            var target = Path.Combine(root.CreateSubdirectory("dotfiles").FullName, "real.json");
            File.WriteAllText(target, "{}");
            var link = Path.Combine(root.FullName, "appsettings.json");
            File.CreateSymbolicLink(link, target);
            var stranded = Old(target + ".tmp");

            AtomicFile.DeleteStranded(link);

            Assert.False(File.Exists(stranded));
            Assert.True(File.Exists(target));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>The user chose the file and has never heard of the staging file.</summary>
    [Fact]
    public void AFolderThatTakesNoNewFileIsReportedWithTheNameOfTheTarget()
    {
        var target = Path.Combine(Path.GetTempPath(), $"planview-missing-{Guid.NewGuid():N}", "mine.sql");

        var error = Assert.Throws<DirectoryNotFoundException>(() => AtomicFile.WriteAllText(target, "x"));

        Assert.Contains(target, error.Message);
        Assert.DoesNotContain("performancestudio-save-", error.Message);
    }

    private static string StagingName() => $"performancestudio-save-{Guid.NewGuid():N}.tmp";

    private static string Old(string path)
    {
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        return path;
    }
}
