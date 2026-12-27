using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading.Tasks;
using PlanViewer.Ssms;

namespace PlanViewer.Ssms.Installer.Tests;

/// <summary>Which running app gets a plan from SSMS (#1056).</summary>
public class SendToAppTests
{
    private static readonly int Session = Process.GetCurrentProcess().SessionId;

    /// <summary>The app's own pipe, then the one of v1.35.0 and older, which every session shares.</summary>
    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, false)]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, false)]
    public async Task OnlyTheAppInThisSessionGetsThePlan(bool sessionInName, int sessionsAway, bool expected)
    {
        var name = "SendToAppTests_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(
            sessionInName ? name + "_" + Session : name,
            PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var received = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server);
            return await reader.ReadLineAsync();
        });

        Assert.Equal(expected, AppLauncher.TrySendToRunningInstance("plan", name, Session + sessionsAway));

        if (expected)
            Assert.Equal("plan", await received);
    }
}
