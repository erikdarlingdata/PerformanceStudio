using System;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #813: when Performance Studio may make itself the default for .sqlplan. The decision is a
/// function of what the two registry hives hold, so no test here touches the registry.
/// </summary>
public class FileAssociationTests
{
    private const string Ours = "SQLPerformanceStudio.sqlplan";
    private const string Ssms = "SSMS.sqlplan.7fd2ba28";

    [Fact]
    public void WithNothingRegisteredItBecomesTheDefault()
    {
        Assert.True(FileAssociationService.ShouldBecomeDefault(null, null, [], []));
    }

    [Fact]
    public void ItsOwnEntriesAreNotAnotherProgram()
    {
        Assert.True(FileAssociationService.ShouldBecomeDefault(Ours, null, [Ours, ""], [Ours.ToUpperInvariant()]));
    }

    /// <summary>What a computer with SSMS 21 or 22 holds: no default value anywhere, one name under HKLM.</summary>
    [Fact]
    public void SsmsRegisteredOnlyAsAnOpenWithEntryMachineWideKeepsTheExtension()
    {
        Assert.False(FileAssociationService.ShouldBecomeDefault(null, null, [], [Ssms]));
    }

    [Theory]
    [InlineData("Other.sqlplan", null, null, null)]
    [InlineData(null, "Other.sqlplan", null, null)]
    [InlineData(null, null, "Other.sqlplan", null)]
    [InlineData(null, null, null, "Other.sqlplan")]
    public void AnyOtherRegistrationKeepsTheExtension(
        string? userDefault, string? machineDefault, string? userOpenWith, string? machineOpenWith)
    {
        Assert.False(FileAssociationService.ShouldBecomeDefault(
            userDefault,
            machineDefault,
            userOpenWith == null ? [Ours] : [Ours, userOpenWith],
            machineOpenWith == null ? Array.Empty<string>() : [machineOpenWith]));
    }
}
