using System.Collections.Generic;
using PlanViewer.Ssms;

namespace PlanViewer.Ssms.Installer.Tests;

/// <summary>The file the user picks under "Locate Performance Studio" in SSMS (#1005).</summary>
public class LocateAppTests
{
    readonly List<string> _saved = new();
    readonly List<string> _errors = new();

    [Theory]
    [InlineData(@"C:\Apps\Studio\Setup.exe")]
    [InlineData(@"C:\Apps\Studio\PlanViewer.App (2).exe")]
    public void AFileOfAnotherNameIsRefusedAndNothingIsSaved(string path)
    {
        Assert.Null(AppLauncher.UseChosenFile(path, _saved.Add, _errors.Add));

        Assert.Empty(_saved);
        Assert.Contains(path, Assert.Single(_errors));
    }

    [Theory]
    [InlineData(@"C:\Apps\Studio\PlanViewer.App.exe")]
    [InlineData(@"C:\Apps\Studio\planviewer.app.EXE")]
    public void TheAppsOwnExeIsTakenAndItsFolderSaved(string path)
    {
        Assert.Equal(path, AppLauncher.UseChosenFile(path, _saved.Add, _errors.Add));

        Assert.Equal(@"C:\Apps\Studio", Assert.Single(_saved));
        Assert.Empty(_errors);
    }
}
