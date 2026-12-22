using System;
using System.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace PlanViewer.App.Controls;

/// <summary>
/// What the editor knows about the run in progress: the bar under it, and the cancel that its
/// Cancel button and Escape share.
/// </summary>
public partial class QuerySessionControl
{
    /// <summary>The run that has not ended yet, or null. The newest, when one replaced another.</summary>
    private CancellationTokenSource? _runningRun;

    /// <summary>
    /// Shows <paramref name="run"/> in the editor until the returned value is disposed, which a
    /// <c>using</c> in the run's method does on every way out of it.
    /// </summary>
    private RunShown ShowRunInEditor(CancellationTokenSource run, string status)
    {
        _runningRun = run;
        RunStatusText.Text = status;
        RunProgressBar.IsIndeterminate = true;
        RunCancelButton.IsEnabled = true;
        RunBar.IsVisible = true;
        /* Heard from the token, so the bar follows a cancel from anywhere: its own button, Escape,
           and the Cancel button and Escape of the run's loading tab. */
        run.Token.Register(() => ShowCancelPending(run));
        return new RunShown(this, run);
    }

    /// <summary>A cancel is requested and the run has not ended: the bar says so until it does.</summary>
    private void ShowCancelPending(CancellationTokenSource run)
    {
        if (!ReferenceEquals(_runningRun, run)) return;

        RunStatusText.Text = "Cancelling...";
        RunProgressBar.IsIndeterminate = false;
        RunCancelButton.IsEnabled = false;
    }

    /// <summary>Cancels the run in progress. False when there is none left to cancel.</summary>
    private bool CancelRunningRun()
    {
        if (_runningRun is not { IsCancellationRequested: false } run) return false;

        run.Cancel();
        return true;
    }

    private readonly struct RunShown(QuerySessionControl session, CancellationTokenSource run) : IDisposable
    {
        public void Dispose()
        {
            // A run that a newer one replaced ends late, and the bar is the newer one's by then.
            if (!ReferenceEquals(session._runningRun, run)) return;

            session._runningRun = null;
            session.RunBar.IsVisible = false;
            session.RunProgressBar.IsIndeterminate = false;
        }
    }

    private void RunCancel_Click(object? sender, RoutedEventArgs e)
    {
        CancelRunningRun();
        FocusEditor();
    }

    /// <summary>
    /// Escape in the text cancels the run. Tunnelled, because the editor marks every Escape handled,
    /// so <see cref="OnKeyDown"/> never hears one from there. The keyword list and the find box
    /// keep their own Escape, which closes them.
    /// </summary>
    private void OnEditorEscapePreview(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !ReferenceEquals(e.Source, QueryEditor.TextArea)) return;
        if (_completionWindow != null || QueryEditor.SearchPanel?.IsOpened == true) return;
        if (CancelRunningRun()) e.Handled = true;
    }
}
