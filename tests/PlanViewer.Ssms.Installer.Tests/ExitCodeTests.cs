using InstallerProgram = PlanViewer.Ssms.Installer.Program;

namespace PlanViewer.Ssms.Installer.Tests;

/// <summary>What the installer says, and whether it succeeds, for each exit code of VSIXInstaller (#1005).</summary>
public class ExitCodeTests
{
    [Fact]
    public void ZeroIsInstalled()
    {
        var outcome = InstallerProgram.DescribeExitCode(0, "SSMS 22");

        Assert.True(outcome.Installed);
        Assert.Contains("installed into SSMS 22", outcome.Line);
    }

    [Fact]
    public void AlreadyInstalledIsNotAFailure()
    {
        var outcome = InstallerProgram.DescribeExitCode(1001, "SSMS 22");

        Assert.True(outcome.Installed);
        Assert.Contains("already installed", outcome.Line);
        Assert.DoesNotContain("FAILED", outcome.Line);
    }

    [Theory]
    [InlineData(1021, "does not support")]
    [InlineData(1023, "Close SSMS")]
    [InlineData(2003, "does not support")]
    [InlineData(2004, "Close SSMS")]
    [InlineData(2005, "cancelled")]
    public void ACommonFailureSaysWhy(int exitCode, string reason)
    {
        var outcome = InstallerProgram.DescribeExitCode(exitCode, "SSMS 22");

        Assert.False(outcome.Installed);
        Assert.StartsWith($"FAILED (exit code {exitCode}).", outcome.Line);
        Assert.Contains(reason, outcome.Line);
    }

    [Fact]
    public void AnyOtherCodeIsAFailureWithItsNumber()
    {
        var outcome = InstallerProgram.DescribeExitCode(7, "SSMS 22");

        Assert.False(outcome.Installed);
        Assert.Equal("FAILED (exit code 7).", outcome.Line);
    }
}
