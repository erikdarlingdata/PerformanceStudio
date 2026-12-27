using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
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
    private void ShowParameters(PlanStatement statement)
    {
        ParametersContent.Children.Clear();
        SetParametersCardWidth(0);
        ParametersCard.IsVisible = true;

        var parameters = statement.Parameters;

        /* A variable that OPTIMIZE FOR gives UNKNOWN has no compiled value for that reason. The list form names the
           variables, and OPTIMIZE FOR UNKNOWN covers every one. */
        var namedUnknown = PlanAnalyzer.OptimizeForUnknownVariables(statement);
        var allUnknown = PlanAnalyzer.HasStatementWideOptimizeForUnknown(statement);
        bool GivenUnknown(string name) => allUnknown || namedUnknown.Contains(name, StringComparer.OrdinalIgnoreCase);

        if (parameters.Count == 0)
        {
            ParametersHeader.Text = "Parameters";
            var (names, localVars) = UnresolvedVariables(statement);
            // A cached or an estimated plan writes no parameter list at all when every value is UNKNOWN.
            var givenUnknown = names.Where(GivenUnknown).ToList();
            var unexplained = localVars.Where(n => !GivenUnknown(n)).ToList();
            // With no parameters, these names are the only thing the card has to say.
            ParametersCard.IsVisible = givenUnknown.Count > 0 || unexplained.Count > 0;
            if (ParametersCard.IsVisible)
            {
                if (givenUnknown.Count > 0)
                    AddOptimizeForUnknownNote(allUnknown, givenUnknown);
                var kindOf = PlanAnalyzer.VariableKinds(statement);
                var certain = unexplained.Where(n => kindOf(n) == PlanAnalyzer.VariableKind.LocalVariable).ToList();
                var notKnown = unexplained.Except(certain).ToList();
                if (certain.Count > 0)
                {
                    AddParameterAnnotation(
                        $"Local variables detected ({string.Join(", ", certain)}): values not captured in plan XML",
                        "WarningBrush");
                }
                if (notKnown.Count > 0)
                {
                    var why = PlanAnalyzer.ParameterSniffingTurnedOffBy(statement) is { } sniffingOff
                        ? $"{sniffingOff} turns parameter sniffing off, so the plan has"
                        : "The plan has";
                    AddParameterAnnotation(
                        $"{why} no values for these parameters or local variables: {string.Join(", ", notKnown)}",
                        "WarningBrush");
                }
            }
            return;
        }

        ParametersHeader.Text = $"Parameters ({parameters.Count})";

        var allCompiledNull = parameters.All(p => p.CompiledValue == null);
        // The cell of a parameter the hint gives UNKNOWN says so, and keeps the Compiled column when no other has a value.
        string? CompiledText(PlanParameter p) => p.CompiledValue ?? (GivenUnknown(p.Name) ? "UNKNOWN" : null);
        var hasCompiled = parameters.Any(p => CompiledText(p) != null);
        var hasRuntime = parameters.Any(p => p.RuntimeValue != null);

        /* A 4-column grid: Name | Data Type | Compiled | Runtime, with Compiled and Runtime shown only when at least one
           parameter has that value. The grid is never wider than its card, which cuts what is past its edge with no
           ellipsis. The name and data type columns size to their text: a name's cells stop at ParameterNameMaxWidth and a
           data type's at ParameterTypeMaxWidth (AddParamCell), and a header is never cut. Each value column is a star
           column that keeps the width of its header word and of ParameterValueMinChars characters, so a long value is cut
           with an ellipsis, keeps a useful width and carries its text in a tooltip. The card is then raised to what those
           four columns need (SizeParametersCard): the strip scrolls sideways when the cards are wider than the window. */
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        int compiledCol = -1, runtimeCol = -1;
        int nextCol = 2;
        if (hasCompiled)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            compiledCol = nextCol++;
        }
        if (hasRuntime)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            runtimeCol = nextCol++;
        }
        // If neither compiled nor runtime, still add one value column for "?"
        if (!hasCompiled && !hasRuntime)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            compiledCol = nextCol++;
        }

        int rowIndex = 0;

        var columnHeaderBrush = FindBrushResource("InsightParamsBrush");
        var valueBrush = FindBrushResource("ForegroundBrush");
        var missingBrush = FindBrushResource("ErrorBrush");
        var sniffedBrush = FindBrushResource("WarningBrush");

        // Header row
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        AddParamCell(grid, rowIndex, 0, "Parameter", columnHeaderBrush, FontWeight.SemiBold, isHeader: true);
        AddParamCell(grid, rowIndex, 1, "Data Type", columnHeaderBrush, FontWeight.SemiBold, isHeader: true);
        if (compiledCol >= 0)
            AddParamCell(grid, rowIndex, compiledCol, hasCompiled ? "Compiled" : "Value", columnHeaderBrush, FontWeight.SemiBold, isHeader: true);
        if (runtimeCol >= 0)
            AddParamCell(grid, rowIndex, runtimeCol, "Runtime", columnHeaderBrush, FontWeight.SemiBold, isHeader: true);
        rowIndex++;

        foreach (var param in parameters)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            // Name
            AddParamCell(grid, rowIndex, 0, param.Name, valueBrush, FontWeight.SemiBold);

            // Data type
            AddParamCell(grid, rowIndex, 1, param.DataType, valueBrush);

            // Compiled value
            if (compiledCol >= 0)
            {
                var compiledText = CompiledText(param);
                var compiledBrush = compiledText != null || allCompiledNull
                    ? valueBrush : missingBrush;
                AddParamCell(grid, rowIndex, compiledCol, compiledText ?? (allCompiledNull ? "" : "?"), compiledBrush);
            }

            // Runtime value — amber if it differs from compiled
            if (runtimeCol >= 0)
            {
                var runtimeText = param.RuntimeValue ?? "";
                var sniffed = param.RuntimeValue != null
                    && param.CompiledValue != null
                    && param.RuntimeValue != param.CompiledValue;
                // The tooltip is the only place a cut value can be read in the card, so it carries the value too.
                var tooltip = sniffed
                    ? $"{runtimeText}\nRuntime value differs from compiled: possible parameter sniffing"
                    : null;
                AddParamCell(grid, rowIndex, runtimeCol, runtimeText,
                    sniffed ? sniffedBrush : valueBrush, tooltip: tooltip);
            }

            rowIndex++;
        }

        ParametersContent.Children.Add(grid);

        /* A plan can load before the viewer is in a window, and the cells take the window's font when it is, so the
           columns and the card are sized now and again when the grid is attached. */
        SizeParametersCard(grid);
        grid.AttachedToVisualTree += (_, _) =>
        {
            if (ParametersContent.Children.Contains(grid))
                SizeParametersCard(grid);
        };

        // Annotations
        if (namedUnknown.Count > 0)
            AddOptimizeForUnknownNote(allUnknown, namedUnknown);

        // A parameter the hint names has no compiled value for that reason, so only the others are left to explain.
        if (allCompiledNull && parameters.Any(p => !namedUnknown.Contains(p.Name, StringComparer.OrdinalIgnoreCase)))
        {
            // RECOMPILE is named only when the statement carries it. Compiled values are also absent
            // when the plan was captured without them, and the card says so rather than naming a
            // hint the statement does not have.
            var hasRecompile = PlanAnalyzer.HasRecompile(statement);
            var kindOf = PlanAnalyzer.VariableKinds(statement);
            var unexplained = parameters.Select(p => p.Name).Where(n => !GivenUnknown(n)).ToList();
            var locals = unexplained.Where(n => kindOf(n) == PlanAnalyzer.VariableKind.LocalVariable).ToList();

            if (allUnknown)
            {
                AddOptimizeForUnknownNote(allUnknown, []);
            }
            else if (hasRecompile)
            {
                AddParameterAnnotation(
                    "OPTION(RECOMPILE): parameter values embedded as literals, not sniffed",
                    "WarningBrush");
            }
            else if (locals.Count > 0)
            {
                // Every name is one, or the text's header or list declares the others.
                AddParameterAnnotation(
                    $"Local variables detected ({string.Join(", ", locals)}): never sniffed, so the plan has no compiled value for them",
                    "WarningBrush");
            }

            if (allUnknown || hasRecompile || locals.Count == unexplained.Count)
            {
                // Said above.
            }
            else if (PlanAnalyzer.ParameterSniffingTurnedOffBy(statement) is { } sniffingOff)
            {
                AddParameterAnnotation(
                    $"{sniffingOff} turns parameter sniffing off: optimizer used average density estimates instead of sniffed values",
                    "WarningBrush");
            }
            else
            {
                AddParameterAnnotation(
                    "Parameter values not captured in the plan: no compiled values, so the values the optimizer sniffed are not known",
                    "WarningBrush");
            }
        }

        var unresolved = UnresolvedVariables(statement).LocalVariables;
        if (unresolved.Count > 0)
        {
            AddParameterAnnotation(
                $"Unresolved variables: {string.Join(", ", unresolved)}, not in parameter list",
                "WarningBrush");
        }
    }

    /// <summary>Says which variables OPTIMIZE FOR gives UNKNOWN: <paramref name="named"/>, or with none named every one,
    /// when <paramref name="allUnknown"/> is set.</summary>
    private void AddOptimizeForUnknownNote(bool allUnknown, IReadOnlyList<string> named)
    {
        if (named.Count == 0 && !allUnknown)
            return;

        var on = named.Count == 0 ? "" : $" on {string.Join(", ", named)}";
        var sniffedValues = named.Count == 1 ? "a sniffed value" : "sniffed values";
        AddParameterAnnotation(
            $"OPTIMIZE FOR UNKNOWN{on}: optimizer used average density estimates instead of {sniffedValues}",
            "AccentBrush");
    }

    /// <summary>The widest a Parameters card name cell gets, in px, its margin not included. A longer name is cut with an
    /// ellipsis and carries its full text in a tooltip.</summary>
    private const double ParameterNameMaxWidth = 160;

    /// <summary>The most a Parameters card data type cell takes, in px, its margin included.</summary>
    private const double ParameterTypeMaxWidth = 96;

    /// <summary>The characters of a value a Parameters card value column always has room for. A longer value is cut with an
    /// ellipsis and carries its full text in a tooltip.</summary>
    private const int ParameterValueMinChars = 12;

    /// <summary>The width the Parameters card needs besides its grid: the card's border, the margins, and room for a
    /// vertical scroll bar.</summary>
    private const double ParametersCardChrome = 37;

    /// <summary>The Parameters column of the insights strip: its minimum before its columns ask for more.</summary>
    private const double ParametersCardDefaultMinWidth = 200;

    /// <summary>What the Parameters grid on show needs of its card, in px; 0 when it needs no more than the usual card.</summary>
    private double _parametersCardNeeded;

    /// <summary>
    /// Sizes the Parameters grid's value columns and the card around it. A value column keeps the width of its header word
    /// and of <see cref="ParameterValueMinChars"/> characters; the name and data type columns take their cells' width; and
    /// the card, a column of the insights strip, is raised to the sum of those and its own chrome, so no column is squeezed
    /// to nothing or has its header cut. The cells are measured on one line, as they would draw with room to spare.
    /// </summary>
    private void SizeParametersCard(Grid grid)
    {
        var cells = grid.Children.OfType<TextBlock>().ToList();
        if (cells.Count == 0)
            return;

        var nameWidth = 0.0;
        var typeWidth = 0.0;
        var headerWidths = new Dictionary<int, double>();
        foreach (var cell in cells)
        {
            cell.Measure(Size.Infinity);
            var width = Math.Ceiling(cell.DesiredSize.Width);
            var column = Grid.GetColumn(cell);
            if (column == 0)
                nameWidth = Math.Max(nameWidth, width);
            else if (column == 1)
                typeWidth = Math.Max(typeWidth, width);
            else if (Grid.GetRow(cell) == 0)
                headerWidths[column] = width;
        }

        var sample = new TextBlock
        {
            Text = new string('0', ParameterValueMinChars),
            FontSize = cells[0].FontSize,
            FontFamily = cells[0].FontFamily,
            Margin = cells[0].Margin
        };
        sample.Measure(Size.Infinity);
        var sampleWidth = Math.Ceiling(sample.DesiredSize.Width);

        var valueWidths = 0.0;
        for (var column = 2; column < grid.ColumnDefinitions.Count; column++)
        {
            var minimum = Math.Max(sampleWidth, headerWidths.GetValueOrDefault(column));
            grid.ColumnDefinitions[column].MinWidth = minimum;
            valueWidths += minimum;
        }

        SetParametersCardWidth(ParametersCardChrome + nameWidth + typeWidth + valueWidths);
    }

    /// <summary>Sets the Parameters card to hold <paramref name="needed"/> px, or to the strip's usual card width when the
    /// card needs no more than that (0 puts it back).</summary>
    private void SetParametersCardWidth(double needed)
    {
        _parametersCardNeeded = Math.Ceiling(needed);
        ArrangeInsightCards();
    }

    private static void AddParamCell(Grid grid, int row, int col, string text, IBrush brush,
        FontWeight fontWeight = default, string? tooltip = null, bool isHeader = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = fontWeight == default ? FontWeight.Normal : fontWeight,
            Foreground = brush,
            Margin = new Thickness(0, 2, 10, 2),
            TextTrimming = TextTrimming.CharacterEllipsis,
            // A stretched cell that a maximum width keeps from filling its column is drawn centred, away from its header.
            HorizontalAlignment = HorizontalAlignment.Left,
            // A trimmed cell is exactly the one whose tip matters, and text with no background
            // only hit-tests its glyphs, so the ellipsis itself would be the only hover target.
            Background = Brushes.Transparent
        };
        // A header word is always shown whole. Below it, a name and a data type size their columns to their cells, so
        // each cell carries its own bound. A value has none: it takes the width of its column.
        if (isHeader)
            tb.TextTrimming = TextTrimming.None;
        else if (col == 0)
            tb.MaxWidth = ParameterNameMaxWidth;
        else if (col == 1)
            tb.MaxWidth = ParameterTypeMaxWidth - tb.Margin.Right;
        if (tooltip != null)
            ToolTip.SetTip(tb, tooltip);
        else if (!isHeader && text.Length > ParameterValueMinChars)
            ToolTip.SetTip(tb, text);
        Grid.SetRow(tb, row);
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    private void AddParameterAnnotation(string text, string brushKey)
    {
        ParametersContent.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontStyle = FontStyle.Italic,
            Foreground = FindBrushResource(brushKey),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
    }

    /* The scan below reads the whole statement on the UI thread, so a statement is scanned once and not on every time it
       is drawn (#929). Its text, parameters and operators do not change once the plan has loaded. */
    private static readonly ConditionalWeakTable<PlanStatement, UnresolvedNames> UnresolvedByStatement = new();

    /// <summary>The names a statement reads that its parameter list does not hold.</summary>
    /// <param name="All">Every one.</param>
    /// <param name="LocalVariables">Those that nothing in the statement's text declares as a parameter.</param>
    private sealed record UnresolvedNames(List<string> All, List<string> LocalVariables);

    private static UnresolvedNames UnresolvedVariables(PlanStatement statement) =>
        UnresolvedByStatement.GetValue(statement, s =>
        {
            var all = FindUnresolvedVariables(s.StatementText, s.Parameters, s.RootNode);
            // A cached plan's text can carry a header or a declaration list, and its names are parameters.
            var kindOf = PlanAnalyzer.VariableKinds(s);
            return new UnresolvedNames(all, all.Count == 0
                ? all
                : all.Where(n => kindOf(n) != PlanAnalyzer.VariableKind.Parameter).ToList());
        });

    private static List<string> FindUnresolvedVariables(string queryText, List<PlanParameter> parameters,
        PlanNode? rootNode = null)
    {
        var unresolved = new List<string>();
        if (string.IsNullOrEmpty(queryText))
            return unresolved;

        var extractedNames = new HashSet<string>(
            parameters.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);

        // Collect table variable names from the plan tree so we don't misreport them as local variables
        var tableVarNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (rootNode != null)
            CollectTableVariableNames(rootNode, tableVarNames);

        /* Names the statement reads, minus system functions (@@ROWCOUNT), literals, quoted names
           and comments, which the shared scan skips, and the names the statement only puts a value
           into: an EXECUTE argument's name or return code, and an assignment's target */
        var withoutTargets = ExternalVariables.BlankAssignmentTargets(queryText);
        foreach (var varName in ParameterSubstitution.FindVariableNames(withoutTargets))
        {
            if (extractedNames.Contains(varName))
                continue;
            if (tableVarNames.Contains(varName))
                continue;

            unresolved.Add(varName);
        }

        return unresolved;
    }

    private static void CollectTableVariableNames(PlanNode node, HashSet<string> names)
    {
        // A table variable has no schema, so ObjectName is its whole name.
        if (PlanAnalyzer.IsTableVariable(node))
            names.Add(node.ObjectName!);
        foreach (var child in node.Children)
            CollectTableVariableNames(child, names);
    }

}
