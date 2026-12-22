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
using Microsoft.SqlServer.TransactSql.ScriptDom;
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
    private async void CopyRepro_Click(object? sender, RoutedEventArgs e)
    {
        var viewer = GetSelectedPlanViewer();
        if (viewer == null)
        {
            SetErrorStatus("Select a plan tab first");
            return;
        }

        var planXml = viewer.RawXml;
        var queryText = viewer.QueryText ?? "";

        if (string.IsNullOrEmpty(queryText) && string.IsNullOrEmpty(planXml))
        {
            SetErrorStatus("No query or plan data available");
            return;
        }

        /* The database the tab was opened against, else the one the plan's object references
           name, else the one the plan was made on (#810, #819). */
        var (planDatabase, databaseNote) = PlanDatabase.Find(planXml);
        var database = viewer.SourceDatabase ?? planDatabase ?? viewer.Origin?.Database ?? _selectedDatabase;

        var reproScript = ReproScriptBuilder.BuildReproScript(
            queryText,
            database,
            planXml,
            isolationLevel: null,
            source: "Performance Studio",
            isAzureSqlDb: viewer.Origin is { } origin
                ? IsAzureSqlDatabase(origin)
                : CurrentOrigin(database) is { } current && IsAzureSqlDatabase(current),
            databaseNote: databaseNote);

        if (await ClipboardHelper.TrySetTextAsync(this, reproScript))
            SetStatus("Repro script copied to clipboard");
        else
            SetErrorStatus("Clipboard busy - could not copy repro script");
    }

    private async void Format_Click(object? sender, RoutedEventArgs e)
    {
        var sql = QueryEditor.Text;
        if (string.IsNullOrWhiteSpace(sql))
            return;

        FormatButton.IsEnabled = false;
        SetStatus("Formatting...");

        try
        {
            var settings = AppSettingsService.Load().FormatOptions ?? new SqlFormatSettings();

            var (formatted, errors, commentCount) = await Task.Run(() => SqlFormattingService.Format(sql, settings));

            if (errors != null && errors.Count > 0)
            {
                await FormatErrorBox(errors).ShowDialog(GetParentWindow());
                var failed = ParseErrorCount(errors);
                SetErrorStatus(failed == 0
                    ? "Format failed"
                    : $"Format failed: {failed} {(failed == 1 ? "error" : "errors")}");
                return;
            }

            ApplyFormattedText(sql, formatted, commentCount);
        }
        catch (Exception ex)
        {
            // async void handler: an unhandled throw here would crash the app.
            SetStatusFromException(ex, "Format failed: ");
        }
        finally
        {
            FormatButton.IsEnabled = true;
        }
    }

    /* A text that was refused for its size has no error in it, so it is not counted as one */
    private static bool Refused(ParseError error) => error.Message == SqlFormattingService.TooLongMessage;

    private static int ParseErrorCount(IList<ParseError> errors) => errors.Count(error => !Refused(error));

    /// <summary>The message box that lists why a script could not be formatted.</summary>
    internal Window FormatErrorBox(IList<ParseError> errors)
    {
        var dialog = new Window
        {
            Title = "SQL Format Error",
            Width = 500,
            Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = GetParentWindow().Icon,
            Background = (IBrush)this.FindResource("BackgroundBrush")!,
            Foreground = (IBrush)this.FindResource("ForegroundBrush")!
        };
        /* A refusal has no line to look at unless it is one of several batches */
        static string Line(ParseError error) =>
            !Refused(error) ? $"Line {error.Line}: {error.Message}"
            : error.Line > 1 ? $"From line {error.Line}: {error.Message}"
            : error.Message;
        var parseErrors = ParseErrorCount(errors);

        Helpers.DialogKeys.SetMessage(dialog, this, new StackPanel
        {
            Children =
            {
                new TextBlock
                {
                    Text = parseErrors == 0
                        ? "Could not format"
                        : $"Could not format: {parseErrors} parse {(parseErrors == 1 ? "error" : "errors")}",
                    FontWeight = Avalonia.Media.FontWeight.Bold,
                    FontSize = 14,
                    Margin = new Avalonia.Thickness(0, 0, 0, 10)
                },
                new TextBlock
                {
                    Text = string.Join("\n", errors.Select(Line)),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12
                }
            }
        });
        return dialog;
    }

    /// <summary>
    /// Puts <paramref name="formatted"/> into the editor, but only if the document still holds
    /// <paramref name="snapshot"/>, the text the formatting was done on. Formatting runs on a
    /// background task; text typed in the meantime would otherwise be replaced by the
    /// formatted copy of what was there before. Returns false, and leaves the document alone,
    /// when it changed, and says so in the status line. When the original held comments
    /// (<paramref name="commentCount"/>), the formatted text does not, and the status line says
    /// how many were removed. The replace is one undo step, so Ctrl+Z brings them back.
    /// </summary>
    internal bool ApplyFormattedText(string snapshot, string formatted, int commentCount = 0)
    {
        if (!string.Equals(QueryEditor.Document.Text, snapshot, StringComparison.Ordinal))
        {
            SetErrorStatus("Format skipped: the text changed while it was formatting");
            return false;
        }

        var caretOffset = QueryEditor.CaretOffset;

        QueryEditor.Document.BeginUpdate();
        try
        {
            QueryEditor.Document.Replace(0, QueryEditor.Document.TextLength, formatted);
        }
        finally
        {
            QueryEditor.Document.EndUpdate();
        }

        RefreshSyntaxHighlighting();

        QueryEditor.CaretOffset = Math.Min(caretOffset, QueryEditor.Document.TextLength);
        /* Short on purpose: the status strip is capped at 240 px and trims the rest to an ellipsis.
           The longer "Formatted: 2 comments removed. Ctrl+Z puts them back." lost its last words. */
        if (commentCount > 0)
            ShowSaveNotice($"{commentCount} {(commentCount == 1 ? "comment" : "comments")} removed. Ctrl+Z undoes it.");
        else
            SetStatus("Formatted");
        return true;
    }
}
