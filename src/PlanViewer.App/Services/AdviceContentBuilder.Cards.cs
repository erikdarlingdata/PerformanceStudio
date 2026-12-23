using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Services;

/// <summary>
/// The card view of an <see cref="AnalysisResult"/>: a header strip — server line, labelled
/// context facts, chips — over one card per statement, in place of the monospace report
/// the pane used to print.
///
/// <para>The report itself has not moved. <see cref="TextFormatter"/> still writes it from the same
/// model and the Copy button still hands out exactly those bytes — this file is a second view over
/// that model, not a transformation of its text, which is the only arrangement in which the two can
/// be changed independently without one quietly reformatting the other.</para>
/// </summary>
internal static partial class AdviceContentBuilder
{
    /* The card path's own colours. Those it shares with the text renderer are in
       AdviceContentBuilder.cs. All of them are design tokens. */
    private static readonly SolidColorBrush CardSurfaceBrush = FromTheme("BackgroundLightBrush", "#22252D");
    private static readonly SolidColorBrush ChipGroundBrush = FromTheme("BackgroundDarkBrush", "#15171C");
    private static readonly SolidColorBrush AccentTokenBrush = FromTheme("AccentBrush", "#2eaef1");
    private static readonly SolidColorBrush MissingIndexTokenBrush = FromTheme("InsightIndexBrush", "#FFB347");
    private static readonly SolidColorBrush QuietTextBrush = FromTheme("ForegroundMutedBrush", "#B0B6C0");

    /// <summary>
    /// Statement count up to which every card opens expanded. Past it the reader is scrolling a
    /// list, not reading a report, and wants the titles first. The closed cards hide the finding
    /// titles, so past it the header strip lists the finding types and each card counts its info
    /// findings.
    /// </summary>
    private const int ExpandedByDefaultCeiling = 3;

    internal static StackPanel BuildCards(AnalysisResult analysis, Action<AdviceNodeLink>? onNodeClick)
    {
        var panel = new StackPanel { Margin = new Avalonia.Thickness(4, 0) };

        var expanded = analysis.Statements.Count <= ExpandedByDefaultCeiling;
        panel.Children.Add(BuildHeaderStrip(analysis, listFindingTypes: !expanded));

        /* Operator ids restart in every statement, so each card wires its own links and hands the
           statement's position along with the number. The header strip holds no node references,
           so it is left out rather than wired with a statement it cannot name. */
        for (int i = 0; i < analysis.Statements.Count; i++)
        {
            var card = BuildStatementCard(
                analysis, analysis.Statements[i], i + 1, expanded, analysis.Statements.Count == 1);
            if (onNodeClick != null)
                MakeNodeRefsClickable(card, i, onNodeClick);
            panel.Children.Add(card);
        }

        MakeTextBlocksHitTestable(panel);

        return panel;
    }

    // -----------------------------------------------------------------------------------
    // Header strip
    // -----------------------------------------------------------------------------------

    /// <summary>
    /// Server line, the context facts as labelled rows, the deviating settings as chips, then
    /// whether the numbers are actual or estimated. With several statements the last row also
    /// carries their totals. With one statement the totals are that statement's own counts, so its
    /// card says them and the strip does not. The context facts are rows rather than chips (#540):
    /// seven neutral facts in identical pills made a row to decode where the old report had a block
    /// to scan. <paramref name="listFindingTypes"/> adds the finding types, for cards that start
    /// closed.
    /// </summary>
    private static Border BuildHeaderStrip(AnalysisResult analysis, bool listFindingTypes)
    {
        var body = new StackPanel();

        var title = ServerTitle(analysis);
        if (title != null)
        {
            body.Children.Add(new SelectableTextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = LabelBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Avalonia.Thickness(0, 0, 0, 6)
            });
        }

        var facts = ContextFacts(analysis.ServerContext);
        if (facts != null)
            body.Children.Add(facts);

        var outliers = OutlierChips(analysis.ServerContext);
        if (outliers.Count > 0)
            body.Children.Add(ChipRow(outliers));

        var summary = analysis.Summary;
        var stats = new List<Border>();
        if (analysis.Statements.Count != 1)
        {
            stats.Add(Chip(Plural(summary.TotalStatements, "statement"), AccentTokenBrush));
            /* The counts the cards below are built from, so the strip is their sum. */
            stats.AddRange(FindingCountChips(
                analysis.Statements.SelectMany(CollectFindings).ToList(), summary.MissingIndexes));
        }
        stats.Add(Chip(summary.HasActualStats ? "actual stats" : "estimated plan", QuietTextBrush));
        body.Children.Add(ChipRow(stats));

        if (listFindingTypes && summary.WarningTypes.Count > 0)
        {
            var types = ChipRow(summary.WarningTypes.Select(t => Chip(t, QuietTextBrush)).ToList());
            types.Children.Insert(0, new SelectableTextBlock
            {
                Text = "Finding types",
                FontSize = 12,
                Foreground = QuietTextBrush,
                Margin = new Avalonia.Thickness(0, 0, 8, 4)
            });
            body.Children.Add(types);
        }

        return new Border
        {
            Background = CardSurfaceBrush,
            CornerRadius = new Avalonia.CornerRadius(6),
            Padding = new Avalonia.Thickness(12, 10),
            Margin = new Avalonia.Thickness(0, 4, 0, 0),
            Child = body
        };
    }

    /// <summary>
    /// The one line naming what was analysed, connected or not. Null when the plan carries no
    /// server identity at all, so the strip opens on the counts rather than on a blank row.
    /// </summary>
    private static string? ServerTitle(AnalysisResult analysis)
    {
        var ctx = analysis.ServerContext;
        if (ctx == null)
            return analysis.SqlServerBuild != null ? $"SQL Server {analysis.SqlServerBuild}" : null;

        var name = string.IsNullOrWhiteSpace(ctx.ServerName) ? "SQL Server" : ctx.ServerName;
        var version = string.Join(" ", new[]
            {
                ctx.EditionLabel(),
                ctx.ProductVersion,
                ctx.ProductLevel is null or "RTM" ? null : ctx.ProductLevel
            }
            .Where(p => !string.IsNullOrWhiteSpace(p))!);

        return version.Length > 0 ? $"{name}, {version}" : name;
    }

    /// <summary>
    /// The neutral facts the report prints under Server Context — hardware, the three instance
    /// settings, the database — as labelled rows. These shipped as chips first, and a user said
    /// the old report was easier to read, naming this section (#540): a chip earns its keep by
    /// popping out of a row, and seven facts that are all supposed to be there pop nothing.
    /// Labels give the block back its shape; the pills that remain (<see cref="OutlierChips"/>)
    /// are the ones with something to say.
    /// </summary>
    private static Grid? ContextFacts(ServerContextResult? ctx)
    {
        if (ctx == null)
            return null;

        var rows = new List<(string Label, string Value)>();

        if (ctx.CpuCount > 0)
            rows.Add(("Hardware", $"{ctx.CpuCount:N0} CPUs, {ctx.PhysicalMemoryMB:N0} MB RAM"));
        else if (ctx.HardwareNote != null)
            rows.Add(("Hardware", ctx.HardwareNote));

        rows.Add(("Instance", ctx.SettingsNote ??
            $"MAXDOP {ctx.MaxDop}, cost threshold {ctx.CostThresholdForParallelism}, " +
            $"max memory {ctx.MaxServerMemoryMB:N0} MB"));

        if (ctx.DatabaseNote != null)
            rows.Add(("Database", ctx.DatabaseNote));

        if (ctx.Database is { } db)
        {
            var collation = string.IsNullOrWhiteSpace(db.CollationName) ? "" : $", {db.CollationName}";
            rows.Add(("Database", $"{db.Name} (compat {db.CompatibilityLevel}{collation})"));
        }

        if ((ctx.Database?.ScopedConfigsNote ?? ctx.ScopedConfigsNote) is { } scopedConfigsNote)
            rows.Add(("Scoped configs", scopedConfigsNote));

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            // Bottom 4 meets the next chip row's top 4 to keep the strip's 8px block rhythm.
            Margin = new Avalonia.Thickness(0, 2, 0, 4)
        };

        for (int i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var rowTop = i == 0 ? 0 : 2;

            var label = new SelectableTextBlock
            {
                Text = rows[i].Label,
                FontSize = 12,
                Foreground = QuietTextBrush,
                Margin = new Avalonia.Thickness(0, rowTop, 12, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            Grid.SetRow(label, i);
            grid.Children.Add(label);

            var value = new SelectableTextBlock
            {
                Text = rows[i].Value,
                FontSize = 12,
                Foreground = ValueBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Avalonia.Thickness(0, rowTop, 0, 0)
            };
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
        }

        return grid;
    }

    /// <summary>
    /// The settings that deviate from a healthy default — the report's indented "notable" lines,
    /// plus non-default scoped configs — as chips on the severity colours. A short row of things
    /// worth a second look is what a chip row is for.
    /// </summary>
    private static List<Border> OutlierChips(ServerContextResult? ctx)
    {
        var chips = new List<Border>();

        if (ctx?.Database is { } db)
        {
            if (db.SnapshotIsolationState > 0)
                chips.Add(Chip("Snapshot isolation ON", WarningBrush));
            if (db.ReadCommittedSnapshot)
                chips.Add(Chip("RCSI ON", WarningBrush));
            if (!db.AutoCreateStats)
                chips.Add(Chip("Auto create stats OFF", CriticalBrush));
            if (!db.AutoUpdateStats)
                chips.Add(Chip("Auto update stats OFF", CriticalBrush));
            if (db.AutoUpdateStatsAsync)
                chips.Add(Chip("Auto update stats async ON", WarningBrush));
            if (db.ParameterizationForced)
                chips.Add(Chip("Forced parameterization ON", WarningBrush));
        }

        /* Beside the database's facts when they could not be read. */
        foreach (var sc in ctx?.Database?.NonDefaultScopedConfigs ?? ctx?.NonDefaultScopedConfigs ?? [])
            chips.Add(Chip(sc.Describe(), WarningBrush));

        return chips;
    }

    // -----------------------------------------------------------------------------------
    // Statement cards
    // -----------------------------------------------------------------------------------

    /// <summary>
    /// One statement, as a card on a neutral surface. The header's chips carry the verdict.
    /// </summary>
    private static Border BuildStatementCard(
        AnalysisResult analysis,
        StatementResult stmt,
        int ordinal,
        bool expandedByDefault,
        bool onlyStatement)
    {
        var findings = CollectFindings(stmt);
        var header = StatementHeader(
            stmt, ordinal, findings, onlyStatement, startsClosed: !expandedByDefault, out var preview);

        var expander = new Expander
        {
            IsExpanded = expandedByDefault,
            /* Fluent fills the header row with its own surface, which on a card ground reads as a
               second panel sitting inside the first. Only the resting fill is cleared — the
               pointer-over and pressed fills are separate keys and stay, so the header still
               answers the mouse. */
            Resources = { ["ExpanderHeaderBackground"] = Brushes.Transparent },
            Header = header,
            Content = StatementBody(analysis, stmt, findings),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            Padding = new Avalonia.Thickness(0),
            Foreground = LabelBrush,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };

        ToggleOnTextClick(expander, header);

        /* An open card shows the statement in full right under the header. */
        if (preview != null)
        {
            preview.IsVisible = !expander.IsExpanded;
            expander.PropertyChanged += (_, e) =>
            {
                if (e.Property == Expander.IsExpandedProperty)
                    preview.IsVisible = !expander.IsExpanded;
            };
        }

        return new Border
        {
            Background = CardSurfaceBrush,
            CornerRadius = new Avalonia.CornerRadius(6),
            Margin = new Avalonia.Thickness(0, 8, 0, 0),
            ClipToBounds = true,
            Child = expander
        };
    }

    /// <summary>How far the pointer may move between press and release for it still to be a click.</summary>
    private const double ClickSlop = 4;

    /// <summary>
    /// Opens and closes a card on a click on its title, chips or query line. Those are selectable
    /// text blocks, which take the press to start a selection, so the Expander's header button never
    /// saw it and only the chevron and the gaps worked. The text stays selectable: a press that
    /// moves, or leaves characters selected, is a selection and toggles nothing. A press that no
    /// text block took reaches the header button, which toggles by itself. A double click selects a
    /// word, so its second press takes back what the first click toggled.
    /// </summary>
    private static void ToggleOnTextClick(Expander expander, Control header)
    {
        SelectableTextBlock? pressedBlock = null;
        var pressedAt = default(Avalonia.Point);
        var toggledByLastClick = false;

        header.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressedBlock = null;
            var undoToggle = toggledByLastClick && e.ClickCount > 1;
            toggledByLastClick = false;
            if (!e.Handled || !e.GetCurrentPoint(header).Properties.IsLeftButtonPressed)
                return;

            var block = (e.Source as Avalonia.Visual)?.FindAncestorOfType<SelectableTextBlock>(includeSelf: true);
            // A "Node N" link in the query line goes to its operator and does only that.
            if (block == null || IsOnNodeLink(block, e.GetPosition(block)))
                return;

            if (e.ClickCount > 1)
            {
                if (undoToggle)
                    expander.IsExpanded = !expander.IsExpanded;
                return;
            }

            pressedBlock = block;
            pressedAt = e.GetPosition(header);
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        header.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            var block = pressedBlock;
            pressedBlock = null;
            if (block == null || e.InitialPressMouseButton != MouseButton.Left)
                return;

            var moved = e.GetPosition(header) - pressedAt;
            if (Math.Abs(moved.X) > ClickSlop || Math.Abs(moved.Y) > ClickSlop
                || block.SelectionStart != block.SelectionEnd)
                return;

            expander.IsExpanded = !expander.IsExpanded;
            toggledByLastClick = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>
    /// The counts of what was flagged, as chips: suppressed findings out (#651), info findings
    /// apart from warnings (#917).
    /// </summary>
    private static IEnumerable<Border> FindingCountChips(
        List<Finding> findings, int missingIndexes, bool includeInfo = true, bool includeNothingFlagged = true)
    {
        var live = findings.Where(f => !f.Warning.IsSuppressed).ToList();
        var critical = live.Count(f => IsSeverity(f.Warning.Severity, "Critical"));
        var warning = live.Count(f => IsSeverity(f.Warning.Severity, "Warning"));
        var info = live.Count - critical - warning;

        if (critical > 0)
            yield return Chip($"{critical:N0} critical", CriticalBrush);
        if (warning > 0)
            yield return Chip(Plural(warning, "warning"), WarningBrush);
        if (includeInfo && info > 0)
            yield return Chip($"{info:N0} info", SeverityBrush("Info"));
        if (missingIndexes > 0)
            yield return Chip(Plural(missingIndexes, "missing index", "missing indexes"), MissingIndexTokenBrush);
        if (includeNothingFlagged && live.Count == 0 && missingIndexes == 0)
            yield return Chip("nothing flagged", QuietTextBrush);
    }

    /// <summary>
    /// The card title: which statement, and the numbers that say how big it is. The judgment
    /// calls — parallel efficiency, where the waits went — stay in the triage band inside, so the
    /// title never has to be read twice.
    ///
    /// <para><paramref name="preview"/> is the statement's first line, for a closed card; null when
    /// the statement has no text. A plan's only statement also says here how many info findings it
    /// has, or that nothing was flagged, because the header strip does not. A card that starts
    /// closed counts its info findings too, to say which card holds them.</para>
    /// </summary>
    private static Control StatementHeader(
        StatementResult stmt,
        int ordinal,
        List<Finding> findings,
        bool onlyStatement,
        bool startsClosed,
        out SelectableTextBlock? preview)
    {
        var chips = new List<Border>();

        if (stmt.EstimatedCost > 0)
            chips.Add(Chip($"cost {MetricFormatter.FormatCost(stmt.EstimatedCost)}", QuietTextBrush));
        if (stmt.QueryTime is { ElapsedTimeMs: > 0 })
            chips.Add(Chip(MetricFormatter.FormatDuration(stmt.QueryTime.ElapsedTimeMs) + " elapsed", AccentTokenBrush));
        if (stmt.QueryTime is { CpuTimeMs: > 0 })
            chips.Add(Chip(MetricFormatter.FormatDuration(stmt.QueryTime.CpuTimeMs) + " CPU", QuietTextBrush));
        if (stmt.DegreeOfParallelism > 0)
            chips.Add(Chip($"DOP {stmt.DegreeOfParallelism}", QuietTextBrush));

        chips.AddRange(FindingCountChips(findings, stmt.MissingIndexes.Count,
            includeInfo: onlyStatement || startsClosed, includeNothingFlagged: onlyStatement));

        /* The Expander gives a short header its height and centres it, and a taller one no room at all:
           the margin keeps the title off the card's edge. */
        var header = new StackPanel { Margin = new Avalonia.Thickness(4, 8, 0, 8) };
        header.Children.Add(new SelectableTextBlock
        {
            Text = $"Statement {ordinal}",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = LabelBrush,
            TextWrapping = TextWrapping.Wrap
        });
        if (chips.Count > 0)
        {
            var row = ChipRow(chips);
            // The last chips' own margin would be extra room under the title's card.
            row.Margin = new Avalonia.Thickness(0, 4, 0, -4);
            header.Children.Add(row);
        }

        /* A collapsed card has to say what it is holding. The first line of the statement is the
           only thing in here that identifies it to the person who wrote the query. */
        preview = null;
        var firstLine = FirstLine(stmt.StatementText);
        if (firstLine.Length > 0)
        {
            preview = new SelectableTextBlock
            {
                Text = firstLine,
                FontFamily = MonoFont,
                FontSize = 11,
                Foreground = QuietTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Avalonia.Thickness(0, chips.Count > 0 ? 8 : 4, 0, 0)
            };
            header.Children.Add(preview);
        }

        return header;
    }

    /// <summary>
    /// The first line that says something: the separators and blank lines the parser leaves in front
    /// of a statement ("; then a new line") are skipped. Empty when there is nothing else.
    /// </summary>
    private static string FirstLine(string? text)
    {
        var start = 0;
        while (start < text?.Length && (text[start] == ';' || char.IsWhiteSpace(text[start])))
            start++;

        var line = (text?[start..] ?? "").Replace('\r', '\n').Split('\n')[0].Trim();
        return line.Length <= 120 ? line : TextCut.Head(line, 120) + "…";
    }

    // -----------------------------------------------------------------------------------
    // Chips
    // -----------------------------------------------------------------------------------

    /// <summary>
    /// A chip: the accent colour on a recessed ground, sized by its text. Selectable like every
    /// other piece of text in this pane — a count someone wants is a count they can copy.
    /// </summary>
    private static Border Chip(string text, SolidColorBrush accent) =>
        new()
        {
            Background = ChipGroundBrush,
            BorderBrush = accent,
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(10),
            Padding = new Avalonia.Thickness(8, 1),
            Margin = new Avalonia.Thickness(0, 0, 6, 4),
            Child = new SelectableTextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = accent
            }
        };

    private static WrapPanel ChipRow(IReadOnlyList<Border> chips)
    {
        var row = new WrapPanel { Margin = new Avalonia.Thickness(0, 4, 0, 0) };
        foreach (var chip in chips)
            row.Children.Add(chip);
        return row;
    }

    private static string Plural(int count, string singular, string? plural = null) =>
        $"{count:N0} {(count == 1 ? singular : plural ?? singular + "s")}";

    private static bool IsSeverity(string severity, string expected) =>
        severity.Equals(expected, StringComparison.OrdinalIgnoreCase);
}
