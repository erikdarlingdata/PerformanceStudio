using System;
using System.IO;
using System.Linq;
using PlanViewer.Ssms;

namespace PlanViewer.Ssms.Installer.Tests;

/// <summary>The temp files that hand a plan from SSMS to the app (#1049).</summary>
public class HandoffFileTests
{
    [Fact]
    public void TheFileWrittenHasANameThatTheSweepAndTheAppKnow()
    {
        var path = AppLauncher.SavePlanToTemp("<plan/>");
        try
        {
            Assert.True(HandoffFileName.IsMatch(path));
            Assert.Equal("<plan/>", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheSweepDeletesOldFilesOfTheExtensionAndKeepsTheUsersOwn()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "handofftest-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string Make(string name, int hoursOld)
            {
                var path = Path.Combine(folder, name);
                File.WriteAllText(path, "<plan/>");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-hoursOld));
                return path;
            }

            // The names of this version and of the two before it.
            Make(HandoffFileName.Create(), 2);
            Make("ssms_plan_ab12cd34.sqlplan", 2);
            Make("ssms_plan_20250304_101530.sqlplan", 2);
            var kept = new[]
            {
                Make(HandoffFileName.Create(), 0),
                Make("ssms_plan_baseline.sqlplan", 2),
                Make("ssms_plan_version2.sqlplan", 2),
                Make("ssms_plan_before.sqlplan", 2),
            };

            AppLauncher.SweepOldTempPlans(folder);

            Assert.Equal(kept.OrderBy(p => p), Directory.GetFiles(folder).OrderBy(p => p));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
