using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using PlanViewer.App;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What a launch does about a running instance (#930): which arguments it sends, when it exits,
/// which files it then opens itself and whether it is a secondary. The running instance, the slot
/// and the time are all the test's.
///
/// <para>In the serial collection because the decision sets
/// <see cref="SingleInstance.IsSecondaryInstance"/> and <see cref="SingleInstance.StartupArguments"/>.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class SingleInstanceStartupTests
{
    private const string Program = "PerformanceStudio.exe";

    [Fact]
    public void ARunningInstanceThatTakesEveryFileEndsTheLaunch()
    {
        WithTwoFiles((first, second) =>
        {
            var sent = new List<string>();

            var run = Decide(
                [first, "no-such-file.sql", "", second],
                probe: line => { sent.Add(line); return true; },
                claim: () => throw new InvalidOperationException("the slot was not needed"));

            Assert.False(run);
            Assert.Equal([first, second], sent);
            Assert.Null(SingleInstance.StartupArguments);
        });
    }

    [Fact]
    public void ABareLaunchWithTheSlotFreeSendsNothingAndRuns()
    {
        WithTwoFiles((_, _) =>
        {
            var run = Decide([], claim: () => true);

            Assert.True(run);
            Assert.False(SingleInstance.IsSecondaryInstance);
            Assert.Null(SingleInstance.StartupArguments);
        });
    }

    /// <summary>The sentinel goes only once the slot is known to be held, so never to the probe.</summary>
    [Fact]
    public void ABareLaunchBesideAnOwnerAsksItToShowItselfAndExits()
    {
        WithTwoFiles((_, _) =>
        {
            var sent = new List<string>();

            var run = Decide([], send: line => { sent.Add(line); return true; }, claim: () => false);

            Assert.False(run);
            Assert.Equal([SingleInstance.ActivateSentinel], sent);
        });
    }

    [Fact]
    public void AnOwnerThatIsStillStartingTakesTheFileOnceTheSlotIsSeenHeld()
    {
        WithTwoFiles((first, _) =>
        {
            var sent = new List<string>();

            var run = Decide(
                [first], send: line => { sent.Add(line); return true; }, claim: () => false);

            Assert.False(run);
            Assert.Equal([first], sent);
        });
    }

    [Fact]
    public void AFileThatWasTakenIsNotOpenedHereAsWell()
    {
        WithTwoFiles((first, second) =>
        {
            var run = Decide([first, second], probe: line => line == first, claim: () => true);

            Assert.True(run);
            Assert.False(SingleInstance.IsSecondaryInstance);
            Assert.Equal([Program, second], SingleInstance.StartupArguments!);

            var opened = new MainWindow().MainTabControl.Items.OfType<TabItem>()
                .Select(t => t.Content).OfType<QuerySessionControl>()
                .Select(c => c.SourceFilePath)
                .ToList();
            Assert.Contains(second, opened);
            Assert.DoesNotContain(first, opened);
        });
    }

    [Fact]
    public void ASlotThatStaysHeldMakesASecondaryThatKeepsItsOwnArguments()
    {
        WithTwoFiles((first, _) =>
        {
            var run = Decide([first], claim: () => false);

            Assert.True(run);
            Assert.True(SingleInstance.IsSecondaryInstance);
            Assert.Null(SingleInstance.StartupArguments);
        });
    }

    /// <summary>Nothing takes a line unless the test says so, and the time only moves when the launch waits.</summary>
    private static bool Decide(
        string[] args,
        Func<string, bool>? probe = null,
        Func<string, bool>? send = null,
        Func<bool>? claim = null)
    {
        var now = TimeSpan.Zero;
        return PlanViewer.App.Program.HandOverOrRun(
            args, Program, probe ?? (_ => false), send ?? (_ => false), claim!,
            () => now, pause => now += pause);
    }

    /// <summary>On the UI thread, so that no other window is built while the statics are set.</summary>
    private static void WithTwoFiles(Action<string, string> body)
    {
        HeadlessUi.Run(() =>
        {
            var first = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
            var second = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.sql");
            File.WriteAllText(first, "SELECT 1 AS first_argument;");
            File.WriteAllText(second, "SELECT 2 AS second_argument;");
            try
            {
                body(first, second);
            }
            finally
            {
                SingleInstance.IsSecondaryInstance = false;
                SingleInstance.StartupArguments = null;
                File.Delete(first);
                File.Delete(second);
            }
        });
    }
}
