using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.TextMate;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using TextMateSharp.Grammars;

namespace PlanViewer.App.Controls;

public partial class QuerySessionControl : UserControl
{
    /// <summary>The commands on a plan's own right-click menu, which run what the session's toolbar
    /// runs. The menu is on the plan in front, so that is the plan they act on.</summary>
    private void HearPlanMenu(PlanViewerControl viewer)
    {
        viewer.HumanAdviceRequested += (_, _) => HumanAdvice_Click(viewer, new RoutedEventArgs());
        viewer.RobotAdviceRequested += (_, _) => RobotAdvice_Click(viewer, new RoutedEventArgs());
        viewer.CopyReproRequested += (_, _) => CopyRepro_Click(viewer, new RoutedEventArgs());
    }

    private AnalysisResult? GetCurrentAnalysis()
    {
        return GetCurrentAnalysisWithViewer().Analysis;
    }

    private string NoAdviceReason() =>
        SelectedDocument is { Content: PlanViewerControl { LastLoadError: not null } }
            ? PlanViewerControl.NoAdviceText
            : "No plan to analyze";

    private void HumanAdvice_Click(object? sender, RoutedEventArgs e)
    {
        var (analysis, viewer) = GetCurrentAnalysisWithViewer();
        if (analysis == null) { SetErrorStatus(NoAdviceReason()); return; }

        var text = TextFormatter.Format(analysis, System.Globalization.CultureInfo.CurrentCulture);
        ShowAdviceWindow("Human Advice", text, analysis, viewer);
    }

    private void RobotAdvice_Click(object? sender, RoutedEventArgs e)
    {
        var analysis = GetCurrentAnalysis();
        if (analysis == null) { SetErrorStatus(NoAdviceReason()); return; }

        string json;
        try
        {
            json = AnalysisJson.Serialize(analysis, AnalysisJson.Indented);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            /* #430: Avalonia does not guard click handlers, so anything thrown on this path takes the
               process down with no dialog and nothing logged. AnalysisJson's depth ceiling makes this
               unreachable for any plan seen in the field — this catch is here so that "unreachable" is
               not the only thing standing between a deep plan and a silent crash. */
            SetErrorStatus(ex is JsonException
                ? $"Could not build robot advice for this plan. {AnalysisJson.TooDeepMessage}"
                : $"Could not build robot advice for this plan: {ex.Message}");
            return;
        }

        ShowAdviceWindow("Robot Advice", json);
    }

    private void ShowAdviceWindow(string title, string content, AnalysisResult? analysis = null, PlanViewerControl? sourceViewer = null)
    {
        AdviceWindowHelper.Show(GetParentWindow(), title, content, analysis, sourceViewer);
    }
}
