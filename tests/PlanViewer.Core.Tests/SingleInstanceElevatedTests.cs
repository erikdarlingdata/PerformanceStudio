using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using PlanViewer.App;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A launch that is not elevated beside a Studio that is (#930), and the pipe's refusal that both
/// that case and its mirror end on. A mutex and a pipe that grant this user nothing stand in for
/// the elevated process's: the test cannot start one.
///
/// <para>In the serial collection because it sets <see cref="SingleInstance.IsSecondaryInstance"/>.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class SingleInstanceElevatedTests
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public void AMutexThisProcessMayNotOpenIsHeldByAnotherCopy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "access lists are a Windows feature");
        var name = UniqueName(SingleInstance.MutexName);
        using var elevated = SomeoneElsesMutex(name);
        using var own = new OwnFolder();
        // The stand-in does what the elevated copy's mutex does to this launch.
        Assert.Throws<UnauthorizedAccessException>(() => new Mutex(initiallyOwned: true, name, out _));

        Assert.Null(SingleInstance.TryClaimSlot(name, own.Path));

        try
        {
            PlanViewer.App.Program.ClaimSlotForNewInstance(name, own.Path);
            Assert.True(SingleInstance.IsSecondaryInstance, "a second copy would restore the session again");
        }
        finally
        {
            SingleInstance.IsSecondaryInstance = false;
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void APipeThatRefusesThisUserThrowsOnlyWhenAsked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "access lists are a Windows feature");
        var name = UniqueName(SingleInstance.PipeName);
        using var elevated = SomeoneElsesPipe(name);

        Assert.False(PlanViewer.App.Program.TrySendToRunningInstance(
            SingleInstance.ActivateSentinel, maxAttempts: 1, pipeName: name));
        Assert.Throws<UnauthorizedAccessException>(() => PlanViewer.App.Program.TrySendToRunningInstance(
            SingleInstance.ActivateSentinel, maxAttempts: 1, pipeName: name, throwWhenRefused: true));
    }

    /// <summary>The whole wait, with the real claim and the real send.</summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public void ALaunchBesideAnElevatedCopyBecomesASecondaryWithoutWaiting()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "access lists are a Windows feature");
        var name = UniqueName(SingleInstance.MutexName);
        var pipeName = UniqueName(SingleInstance.PipeName);
        using var mutex = SomeoneElsesMutex(name);
        using var pipe = SomeoneElsesPipe(pipeName);
        using var own = new OwnFolder();
        var clock = Stopwatch.StartNew();

        var outcome = PlanViewer.App.Program.HandOverOrClaim(
            new Queue<string>([SingleInstance.ActivateSentinel]),
            message => PlanViewer.App.Program.TrySendToRunningInstance(
                message, maxAttempts: 1, slotIsHeld: true, pipeName, throwWhenRefused: true),
            () => SingleInstance.TryClaimSlot(name, own.Path) != null,
            () => clock.Elapsed,
            _ => Assert.Fail("the launch waited"));

        Assert.Equal(PlanViewer.App.Program.HandOver.Secondary, outcome);
    }

    private static string UniqueName(string name) => $"{name}_elevated_{Guid.NewGuid():N}";

    /// <summary>A mutex that grants SYSTEM alone. The handle that made it keeps its own rights.</summary>
    [SupportedOSPlatform("windows")]
    private static Mutex SomeoneElsesMutex(string name)
    {
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(LocalSystem(), MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(initiallyOwned: false, name, out _, security);
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream SomeoneElsesPipe(string name)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(LocalSystem(), PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            SingleInstance.PipeAddress(name), PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier LocalSystem() => new(WellKnownSidType.LocalSystemSid, null);
}
