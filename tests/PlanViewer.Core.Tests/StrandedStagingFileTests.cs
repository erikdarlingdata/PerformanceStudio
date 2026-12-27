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

    private static string StagingName() => $"performancestudio-save-{Guid.NewGuid():N}.tmp";

    private static string Old(string path)
    {
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        return path;
    }
}
