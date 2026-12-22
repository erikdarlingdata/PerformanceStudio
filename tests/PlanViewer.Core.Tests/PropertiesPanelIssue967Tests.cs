using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The three properties panel fixes of #967.</summary>
public class PropertiesPanelIssue967Tests
{
    [Fact]
    public void AFilterThatMatchesNothingSaysSo()
    {
        WithPanel(_ => { }, (viewer, window) =>
        {
            var filter = viewer.GetLogicalDescendants().OfType<TextBox>().First(c => c.Name == "PropertiesFilterBox");
            Assert.DoesNotContain("No properties match the filter.", OnScreen(viewer));

            filter.Text = "zzzz";
            Settle(window);
            Assert.Contains("No properties match the filter.", OnScreen(viewer));

            filter.Text = "Statistics";
            Settle(window);
            Assert.DoesNotContain("No properties match the filter.", OnScreen(viewer));
        });
    }

    /// <summary>The server's clock is shown as the plan has it, also with an offset on it.</summary>
    [Theory]
    [InlineData("2019-09-26T15:03:34.27", "2019-09-26 15:03")]
    [InlineData("2019-09-26T15:03:34.27+13:00", "2019-09-26 15:03")]
    [InlineData("not a date", "not a date")]
    public void StatisticsShowWhenTheyWereUpdatedAsADateAndTime(string inPlan, string onScreen)
    {
        WithPanel(statement =>
        {
            foreach (var stat in statement.StatsUsage)
                stat.LastUpdate = inPlan;
        }, (viewer, _) =>
        {
            var shown = Texts(viewer).Where(t => t.Contains("Updated: ", StringComparison.Ordinal)).ToList();

            Assert.NotEmpty(shown);
            Assert.All(shown, t => Assert.EndsWith("Updated: " + onScreen, t));
        });
    }

    [Fact]
    public void ALongOperatorNameInOperatorWarningsIsWrapped()
    {
        var table = "dbo." + new string('W', 120);

        WithPanel(statement =>
        {
            var node = statement.RootNode!;
            while (node.Children.Count > 0)
                node = node.Children[0];
            node.FullObjectName = table;
            node.Warnings.Add(new PlanWarning
            {
                WarningType = "Test Warning",
                Message = "test",
                Severity = PlanWarningSeverity.Warning,
            });
        }, (viewer, window) =>
        {
            foreach (var expander in viewer.GetLogicalDescendants().OfType<Expander>())
                expander.IsExpanded = true;
            Settle(window);

            var label = viewer.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text is { } text
                    && text.StartsWith("Node ", StringComparison.Ordinal)
                    && text.EndsWith(table, StringComparison.Ordinal));

            Assert.True(label.TextLayout.TextLines.Count > 1, "the name is on one line, cut at the panel's edge");
        });
    }

    private static IEnumerable<string> Texts(PlanViewerControl viewer) =>
        viewer.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "");

    private static List<string> OnScreen(PlanViewerControl viewer) =>
        viewer.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible)
            .Select(t => t.Text ?? "")
            .ToList();

    /// <summary>Shows the statement's properties of a plan, after <paramref name="arrange"/> has changed the model.</summary>
    private static void WithPanel(Action<PlanStatement> arrange, Action<PlanViewerControl, Window> body) =>
        HeadlessUi.Run(() =>
        {
            var xml = File.ReadAllText(Path.Combine("Plans", "excellent-parallel-spill.sqlplan"))
                .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
            var viewer = new PlanViewerControl();
            Assert.True(viewer.LoadPlan(xml, "plan"), viewer.LastLoadError);
            var window = new Window { Content = viewer, Width = 1400, Height = 900 };
            window.Show();
            try
            {
                Settle(window);
                var statement = PlanStatements.EnumerateAll(viewer.CurrentPlan!).First(s => s.StatsUsage.Count > 1);
                arrange(statement);
                viewer.NavigateToNode(statement.RootNode!.NodeId);
                Settle(window);
                body(viewer, window);
            }
            finally
            {
                window.Close();
            }
        });

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
