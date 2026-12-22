using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class PlanViewerControl : UserControl
{
    /// <summary>The most lines a statement's preview shows in the list. Its tooltip has the whole text.</summary>
    private const int PreviewLines = 6;

    /* Takes the container-aware entries rather than bare statements (#456 follow-up): the grid
       now lists stored procedure and UDF body statements alongside the outer batch, and a row
       needs to say WHICH module its statement came from or five bare SELECTs are indistinguishable. */
    private void PopulateStatementsGrid(List<StatementWithContainer> statements)
    {
        StatementsHeader.Text = $"Statements ({statements.Count})";

        var hasActualTimes = statements.Any(e => e.Statement.QueryTimeStats != null &&
            (e.Statement.QueryTimeStats.CpuTimeMs > 0 || e.Statement.QueryTimeStats.ElapsedTimeMs > 0));
        var hasUdf = statements.Any(e => e.Statement.QueryUdfElapsedTimeMs > 0);

        // Build columns
        StatementsGrid.Columns.Clear();

        StatementsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = GridHeader("#", "Statement order within the plan"),
            Binding = new Avalonia.Data.Binding("Index"),
            Width = new DataGridLength(40),
            MinWidth = 40,
            IsReadOnly = true
        });

        var queryTemplate = new FuncDataTemplate<StatementRow>((row, _) =>
        {
            if (row == null) return new TextBlock();
            var tb = new PreviewTextBlock(row.QueryText, PreviewLines)
            {
                FontSize = 11,
                Margin = new Thickness(4, 2),
                // So the full-text tip covers the whole cell, not just the drawn glyphs.
                Background = Brushes.Transparent
            };
            ToolTip.SetTip(tb, new TextBlock
            {
                Text = row.FullQueryText,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 600,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11
            });
            return tb;
        }, supportsRecycling: false);

        /* Query takes the slack so the measured columns can each be wide enough to spell their own
           header out (round-1 finding V4: "Est. C...", "Cri...", "W..."). */
        StatementsGrid.Columns.Add(new DataGridTemplateColumn
        {
            Header = GridHeader("Query", "Statement text: hover a row for the full text"),
            CellTemplate = queryTemplate,
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            MinWidth = 120,
            IsReadOnly = true
        });

        if (hasActualTimes)
        {
            StatementsGrid.Columns.Add(new TimeColumn
            {
                Header = GridHeader("CPU", "CPU time (ms)"),
                Binding = new Avalonia.Data.Binding("CpuDisplay"),
                Width = new DataGridLength(90),
                MinWidth = 90,
                IsReadOnly = true,
                // A statement with no times has an empty cell, which sorts below 0ms.
                CustomSortComparer = new LongComparer(r => r.HasTimes ? r.CpuMs : -1)
            });
            StatementsGrid.Columns.Add(new TimeColumn
            {
                Header = GridHeader("Elapsed", "Elapsed time (ms)"),
                Binding = new Avalonia.Data.Binding("ElapsedDisplay"),
                Width = new DataGridLength(92),
                MinWidth = 92,
                IsReadOnly = true,
                CustomSortComparer = new LongComparer(r => r.HasTimes ? r.ElapsedMs : -1)
            });
        }

        if (hasUdf)
        {
            StatementsGrid.Columns.Add(new TimeColumn
            {
                Header = GridHeader("UDF", "Scalar UDF elapsed time (ms)"),
                Binding = new Avalonia.Data.Binding("UdfDisplay"),
                Width = new DataGridLength(90),
                MinWidth = 90,
                IsReadOnly = true,
                CustomSortComparer = new LongComparer(r => r.UdfMs)
            });
        }

        if (!hasActualTimes)
        {
            StatementsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = GridHeader("Est. Cost", "Estimated subtree cost"),
                Binding = new Avalonia.Data.Binding("CostDisplay"),
                Width = new DataGridLength(104),
                MinWidth = 104,
                IsReadOnly = true,
                CustomSortComparer = new DoubleComparer(r => r.EstCost)
            });
        }

        StatementsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = GridHeader("Critical", "Critical warnings found on this statement"),
            Binding = new Avalonia.Data.Binding("CriticalDisplay"),
            Width = new DataGridLength(90),
            MinWidth = 90,
            IsReadOnly = true,
            CustomSortComparer = new LongComparer(r => r.Critical)
        });

        StatementsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = GridHeader("Warnings", "Non-critical warnings found on this statement"),
            Binding = new Avalonia.Data.Binding("WarningsDisplay"),
            Width = new DataGridLength(100),
            MinWidth = 100,
            IsReadOnly = true,
            CustomSortComparer = new LongComparer(r => r.Warnings)
        });

        // Build rows
        var rows = new List<StatementRow>();
        for (int i = 0; i < statements.Count; i++)
        {
            var stmt = statements[i].Statement;
            var allWarnings = stmt.PlanWarnings.ToList();
            if (stmt.RootNode != null)
                CollectNodeWarnings(stmt.RootNode, allWarnings);

            var fullText = stmt.StatementText;
            if (string.IsNullOrWhiteSpace(fullText))
                fullText = $"Statement {i + 1}";

            /* The cell starts at the first text: a statement the plan records with the previous one's ";" and the blank
               lines after it would otherwise show nothing of itself. It ends at the last, or line breaks after it
               would count as text that was cut. */
            var previewText = FromFirstText(fullText).TrimEnd();

            /* A body statement gets its module name in front ("dbo.Proc > SELECT ...") in both
               the cell and its tooltip — display only. Copy/open-in-editor read
               row.Statement.StatementText and hand out the statement exactly as the plan
               recorded it, prefix-free. */
            if (!string.IsNullOrEmpty(statements[i].ContainerPath))
            {
                fullText = $"{statements[i].ContainerPath} > {fullText}";
                previewText = $"{statements[i].ContainerPath} > {previewText}";
            }

            var displayText = previewText.Length > 120 ? TextCut.Head(previewText, 120) + "..." : previewText;

            rows.Add(new StatementRow
            {
                Index = i + 1,
                QueryText = displayText,
                FullQueryText = fullText,
                HasTimes = stmt.QueryTimeStats != null,
                CpuMs = stmt.QueryTimeStats?.CpuTimeMs ?? 0,
                ElapsedMs = stmt.QueryTimeStats?.ElapsedTimeMs ?? 0,
                UdfMs = stmt.QueryUdfElapsedTimeMs,
                EstCost = stmt.StatementSubTreeCost,
                Critical = allWarnings.Count(w => !w.IsSuppressed && w.Severity == PlanWarningSeverity.Critical),
                Warnings = allWarnings.Count(w => !w.IsSuppressed && w.Severity == PlanWarningSeverity.Warning),
                Statement = stmt
            });
        }

        StatementsGrid.ItemsSource = rows;
    }

    /// <summary>The text from its first character that is not white space or ";". Comments are text.</summary>
    private static string FromFirstText(string text)
    {
        var start = 0;
        while (start < text.Length && (char.IsWhiteSpace(text[start]) || text[start] == ';'))
            start++;
        return start < text.Length ? text[start..] : text;
    }

    /// <summary>
    /// A grid header that keeps its full text and hangs the units off a tooltip, so the header is
    /// never the thing the column truncates.
    /// </summary>
    private static TextBlock GridHeader(string text, string tip)
    {
        var header = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            // Without a background the text only hit-tests its glyphs, so the tip would appear
            // over the three letters of "CPU" and nowhere else in a 76px header cell.
            Background = Brushes.Transparent
        };
        ToolTip.SetTip(header, tip);
        return header;
    }

    private void StatementsGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (StatementsGrid.SelectedItem is StatementRow row)
            RenderStatement(row.Statement);
    }

    private void StatementsContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        UpdateStatementMenuForSelection();
    }

    /// <summary>
    /// Relabels the statement context menu for the selected statement, and shows the parameterized
    /// variant only when there is a difference between the two forms to choose from (#467).
    ///
    /// <para>Runs when the menu opens rather than when selection changes, so it describes whatever
    /// is selected at the moment it is shown — the same row the two click handlers act on.</para>
    /// </summary>
    private void UpdateStatementMenuForSelection()
    {
        var (_, hasValues, hintRemoved) =
            StatementsGrid.SelectedItem is StatementRow row ? RunnableStatement(row.Statement) : default;

        // Say so on the label rather than substituting silently: the text the plan records and the
        // text that will run are different things, and which one you just copied matters.
        var difference = (hasValues, hintRemoved) switch
        {
            (true, true) => " (with values, without PLAN PER VALUE)",
            (true, false) => " (with values)",
            (false, true) => " (without PLAN PER VALUE)",
            _ => "",
        };
        CopyStatementTextItem.Header = "Copy Query Text" + difference;
        OpenStatementInEditorItem.Header = "Open in Query Editor" + difference;

        ParameterizedStatementSeparator.IsVisible = hasValues;
        CopyParameterizedStatementTextItem.IsVisible = hasValues;
    }

    private async void CopyStatementText_Click(object? sender, RoutedEventArgs e)
    {
        if (StatementsGrid.SelectedItem is not StatementRow row) return;
        var text = RunnableStatement(row.Statement).Text;
        if (string.IsNullOrEmpty(text)) return;

        await ClipboardHelper.TrySetTextAsync(this, text);
    }

    /// <summary>
    /// Copies the statement exactly as the plan records it, parameter names and all. Reachable only
    /// when that differs from the substituted form.
    /// </summary>
    private async void CopyParameterizedStatementText_Click(object? sender, RoutedEventArgs e)
    {
        if (StatementsGrid.SelectedItem is not StatementRow row) return;
        /* Deliberately the plan's copy, truncated or not: this entry exists to hand over the
           placeholder form, and the captured text is the query as written, with literals where the
           plan has parameters. Substituting it here would silently collapse the very distinction the
           entry was added for (#467). Rule 39 reports the truncation instead. */
        var text = row.Statement.StatementText;
        if (string.IsNullOrEmpty(text)) return;

        await ClipboardHelper.TrySetTextAsync(this, text);
    }

    private void OpenInEditor_Click(object? sender, RoutedEventArgs e)
    {
        if (StatementsGrid.SelectedItem is not StatementRow row) return;
        var text = RunnableStatement(row.Statement).Text;
        if (string.IsNullOrEmpty(text)) return;

        RequestOpenInEditor(text);
    }

    /// <summary>Asks whoever shows this plan to open <paramref name="text"/> in a query tab.</summary>
    internal void RequestOpenInEditor(string text) => OpenInEditorRequested?.Invoke(this, text);

    /// <summary>
    /// What Copy Query Text and Open in Query Editor hand over for a statement, whether it holds parameter
    /// values, and whether a hint was taken out. The menu and both actions read this one answer, so a label
    /// cannot disagree with its action.
    /// The PLAN PER VALUE hint of a plan variant is left out, because a query that holds it can't run (#948).
    /// </summary>
    private (string Text, bool HasValues, bool HintRemoved) RunnableStatement(PlanStatement statement)
    {
        var substituted = ResultMapper.SubstituteParameters(
            _recoveredStatementText ?? statement.StatementText, statement.Parameters);

        var text = PlanPerValueHint.Remove(substituted.Text);
        return (text, _recoveredTextHasLiterals || substituted.SubstitutionCount > 0, text != substituted.Text);
    }

    private static void CollectNodeWarnings(PlanNode node, List<PlanWarning> warnings)
    {
        warnings.AddRange(node.Warnings);
        foreach (var child in node.Children)
            CollectNodeWarnings(child, warnings);
    }

    private void ToggleStatements_Click(object? sender, RoutedEventArgs e)
    {
        if (StatementsPanel.IsVisible)
            CloseStatementsPanel();
        else
            ShowStatementsPanel();
    }

    private void CloseStatements_Click(object? sender, RoutedEventArgs e)
    {
        CloseStatementsPanel();
    }

    /// <summary>
    /// A time cell. A value too long for the column, such as 119m 59s, ends in an ellipsis, and the
    /// tooltip has all of it. An empty cell has no tooltip.
    /// </summary>
    private sealed class TimeColumn : DataGridTextColumn
    {
        private static readonly FuncValueConverter<string?, string?> NullWhenEmpty =
            new(text => string.IsNullOrEmpty(text) ? null : text);

        protected override Control GenerateElement(DataGridCell cell, object dataItem)
        {
            var element = base.GenerateElement(cell, dataItem);
            if (element is TextBlock text)
            {
                text.TextTrimming = TextTrimming.CharacterEllipsis;
                text.Bind(ToolTip.TipProperty, new Avalonia.Data.Binding(nameof(TextBlock.Text))
                {
                    RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.Self),
                    Converter = NullWhenEmpty
                });
            }
            return element;
        }
    }

    private void ShowStatementsPanel()
    {
        /* Sized for the widest column set this grid builds: 40 + CPU 90 + Elapsed 92 + UDF 90 +
           Critical 90 + Warnings 100 = 502, plus the Query column's 120 MinWidth, plus the always-
           visible vertical scrollbar and the panel's right border. Anything narrower and the grid
           scrolls sideways on first open, which is the thing the column widths were widened to
           avoid. The splitter is still there for anyone who wants the space back. */
        _statementsWidth = PlanPanelLayout.DefaultStatementsWidth;
        _statementsWidthChosen = false;
        _statementsOpenedLast = true;
        if (_closedByFit == SidePanel.Statements)
            _closedByFit = SidePanel.None;
        RevealStatementsPanel();
        // In a viewer too narrow for this width and the canvas, the panel is given less (FitSidePanels).
        FitSidePanels();
        /* Neither the button's IsVisible nor its divider is set here. Both belong to
           ToolbarOverflow, which owns the other half of that decision — whether the toolbar has
           room for the button at all — and which cannot see a write that lands on a control it has
           already hidden. Saying it this way is what keeps "Statements" out of the chevron menu for
           a plan that has none, and keeps the divider from being stranded on the row alone. */
        Overflow.SetAvailable(StatementsButton, true);
    }

    /// <summary>Shows the Statements panel at the width it asks for. The fit that follows gives it the width the viewer has room for.</summary>
    private void RevealStatementsPanel()
    {
        _statementsColumn.Width = new GridLength(_statementsWidth);
        _statementsFittedWidth = _statementsWidth;
        _statementsSplitterColumn.Width = new GridLength(PlanPanelLayout.StatementsSplitterWidth);
        StatementsSplitter.IsVisible = true;
        StatementsPanel.IsVisible = true;
        StatementsButton.Classes.Set("on", true);
    }

    private void CloseStatementsPanel()
    {
        // A list the person closes, or the list of a plan that is going, is not one for a later fit to bring back.
        if (_closedByFit == SidePanel.Statements)
            _closedByFit = SidePanel.None;
        HideStatementsPanel();
        FitSidePanels();
    }

    private void HideStatementsPanel()
    {
        StatementsPanel.IsVisible = false;
        StatementsSplitter.IsVisible = false;
        _statementsColumn.Width = new GridLength(0);
        _statementsSplitterColumn.Width = new GridLength(0);
        /* Marked here rather than in the click handler, because the click is not the only way this
           panel closes — the panel's own close button goes straight to CloseStatementsPanel, a fit
           closes it in a viewer too narrow for both panels, and so does clearing the plan. Following
           the panel's visibility is what stops the button and the panel disagreeing about whether it
           is open. */
        StatementsButton.Classes.Set("on", false);
    }
}
