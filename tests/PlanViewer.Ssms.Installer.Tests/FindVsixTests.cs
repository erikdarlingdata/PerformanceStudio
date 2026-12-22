using System;
using System.IO;
using InstallerProgram = PlanViewer.Ssms.Installer.Program;

namespace PlanViewer.Ssms.Installer.Tests;

/// <summary>Which file the installer installs: the one the argument names, or the one beside the exe (#1005).</summary>
public sealed class FindVsixTests : IDisposable
{
    readonly string _folder = Path.Combine(Path.GetTempPath(), "PlanViewerFindVsix-" + Guid.NewGuid().ToString("N"));
    readonly string _besideTheExe;

    public FindVsixTests()
    {
        Directory.CreateDirectory(_folder);
        _besideTheExe = Path.Combine(_folder, "PlanViewer.Ssms.vsix");
        File.WriteAllText(_besideTheExe, "beside the exe");
    }

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void WithNoArgumentTheFileBesideTheExeIsUsed()
    {
        Assert.Equal(_besideTheExe, InstallerProgram.FindVsix(new string[0], _folder));
    }

    [Fact]
    public void TheArgumentWinsWhenItsFileExists()
    {
        var named = Path.Combine(_folder, "other.vsix");
        File.WriteAllText(named, "named");

        Assert.Equal(named, InstallerProgram.FindVsix(new[] { named }, _folder));
    }

    [Fact]
    public void AMissingArgumentFileDoesNotInstallTheOneBesideTheExe()
    {
        var mistyped = Path.Combine(_folder, "PlanViewr.Ssms.vsix");

        Assert.Null(InstallerProgram.FindVsix(new[] { mistyped }, _folder));
        Assert.Contains(mistyped, InstallerProgram.VsixNotFoundMessage(new[] { mistyped })[0]);
    }
}
