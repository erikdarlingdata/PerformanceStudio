using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Services;
using PlanViewer.Core.Output;

namespace PlanViewer.Core.Tests;

/// <summary>
/// Human Advice is two views over one <see cref="AnalysisResult"/>: the cards on screen and
/// the plain-text report the Copy button hands out. The report is a frozen contract — people paste
/// it into tickets — so the first test here pins its bytes, and the rest assert that the card view
/// is built from the model rather than from that text.
/// </summary>
public class AdviceCardsTests
{
    private const string GoldenPlan = "key_lookup_plan.sqlplan";
    private const string GoldenFile = "advice-for-humans.key_lookup_plan.txt";

    /// <summary>
    /// The report, character for character, as it read before the pane became cards.
    ///
    /// <para>The Copy button hands out <see cref="TextFormatter"/>'s output untouched, so a
    /// reformatting anywhere between the model and that string would change what lands in someone
    /// else's ticket. Nothing in the rebuild was supposed to; this is what says so.</para>
    ///
    /// <para>Also formats the report a second time after building the cards. "Two views over one
    /// model" only holds while the card builder treats the model as read-only — an in-place sort
    /// for display would reorder the text view too, quietly, for whoever copies afterwards.</para>
    /// </summary>
    [Fact]
    public void TheCopiedReportStillReadsExactlyAsItDid()
    {
        var result = Analyze(GoldenPlan);

        var before = InInvariantCulture(() => TextFormatter.Format(result));

        HeadlessUi.Run(() => AdviceContentBuilder.Build(before, result));

        var after = InInvariantCulture(() => TextFormatter.Format(result));
        Assert.Equal(Normalize(before), Normalize(after));

        var goldenPath = GoldenPath(GoldenFile);
        if (!File.Exists(goldenPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(goldenPath)!);
            File.WriteAllText(goldenPath, before, new UTF8Encoding(false));
            Assert.Fail($"No golden report yet. Wrote one to {goldenPath} — read it, then commit it.");
        }

        // Line endings are the platform's, and this repo normalises them in the index; the
        // contract is the content.
        Assert.Equal(Normalize(File.ReadAllText(goldenPath)), Normalize(before));
    }

    /// <summary>
    /// The card path never looks at the text. Handed a report that says nothing at all, it still
    /// builds the statement out of the model — which is the whole point of the split, and the thing
    /// that stops a change to one view reformatting the other.
    /// </summary>
    [Fact]
    public void TheCardsComeFromTheModelNotFromTheReportText()
    {
        var result = Analyze(GoldenPlan);

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("this text is not the model", result));

            Assert.Contains(
                panel.GetLogicalDescendants().OfType<SelectableTextBlock>(),
                b => b.Text == "Statement 1");
            Assert.Contains("Eggs McLaren", AllText(panel));
            Assert.DoesNotContain("this text is not the model", AllText(panel));
        });
    }

    /// <summary>
    /// With no model — Robot Advice, whose content is raw JSON — the pane still renders the
    /// text line by line. The card path is an addition, not a replacement.
    /// </summary>
    [Fact]
    public void WithNoModelThePaneStillRendersTheTextItWasGiven()
    {
        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("=== Summary ===\nStatements: 1\n"));

            Assert.Contains("Statements: 1", AllText(panel));
        });
    }

    /// <summary>
    /// The expensive-operator block the cards render is the expensive-operator block the report
    /// prints — same operators, same order, same numbers.
    ///
    /// <para>The own-time attribution behind it exists twice: <see cref="TextFormatter"/> keeps its
    /// copy private for the text view, and the card builder has its own. Two copies of an algorithm
    /// drift; this asserts the strings one produces appear verbatim in what the other wrote, so the
    /// day they disagree is the day a test fails rather than the day a window shows two different
    /// top-five lists.</para>
    /// </summary>
    [Fact]
    public void TheCardsOperatorLinesAreTheReportsOperatorLines()
    {
        var result = Analyze("excellent-parallel-spill.sqlplan");
        var stmt = result.Statements[0];

        var report = InInvariantCulture(() => TextFormatter.Format(result));
        var block = InInvariantCulture(() =>
        {
            var sb = new StringBuilder();
            foreach (var (op, timing, stats) in AdviceContentBuilder.ExpensiveOperatorLines(stmt))
            {
                sb.Append(op).Append('\n');
                if (timing != null) sb.Append("    ").Append(timing).Append('\n');
                if (stats != null) sb.Append("    ").Append(stats).Append('\n');
            }
            return sb.ToString();
        });

        Assert.NotEmpty(block);
        Assert.Contains(block, Normalize(report));
    }

    /// <summary>
    /// The chips and the coloured finding titles say how bad it is. Neither the statement card nor
    /// a finding row draws an edge down its left side to say it again, and an expensive operator
    /// draws none as decoration.
    /// </summary>
    [Fact]
    public void NothingOnAStatementCardHasAColouredEdge()
    {
        var withOperators = Analyze("excellent-parallel-spill.sqlplan");
        Assert.NotEmpty(AdviceContentBuilder.ExpensiveOperatorLines(withOperators.Statements[0]));

        HeadlessUi.Run(() =>
        {
            foreach (var panel in new[]
                {
                    Warned("Critical", "Warning"),
                    Show(AdviceContentBuilder.Build("", withOperators))
                })
            {
                var borders = panel.GetLogicalDescendants().OfType<Border>().ToList();

                Assert.NotEmpty(borders);
                Assert.DoesNotContain(borders, b => b.Width == 3);
                Assert.DoesNotContain(borders, b => b.BorderThickness.Left > 0 && b.BorderThickness.Right == 0);
            }
        });
    }

    /// <summary>
    /// The card says in words what the report marks "[SNIFFING]". The two values are beside it, so
    /// the note does not say again that they differ. The report keeps its mark. When a hint or the
    /// like makes it doubtful, the note says "possible" and the reason is under it.
    /// </summary>
    [Theory]
    [InlineData(null, "parameter sniffing", "[SNIFFING]")]
    [InlineData("The reason for the doubt.", "possible sniffing", "[POSSIBLE SNIFFING]")]
    public void AParameterThatMayBeSniffedSaysSoInWords(string? doubt, string note, string mark)
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.Parameters.Add(new ParameterResult
        {
            Name = "@p",
            DataType = "int",
            CompiledValue = "(1)",
            RuntimeValue = "(2)",
            SniffingIssue = true,
            SniffingDoubt = doubt
        });
        var result = Result(stmt);

        HeadlessUi.Run(() =>
        {
            var text = AllText(Show(AdviceContentBuilder.Build("", result)));

            Assert.Contains(note, text);
            Assert.Equal(doubt == null, !text.Contains("possible", StringComparison.Ordinal));
            Assert.Equal(doubt != null, text.Contains("The reason for the doubt.", StringComparison.Ordinal));
            Assert.DoesNotContain("differs", text);
            Assert.DoesNotContain(mark, text);
        });

        Assert.Contains(mark, TextFormatter.Format(result));
    }

    /// <summary>Efficiency at or above the threshold its colour uses has no warning sign.</summary>
    [Fact]
    public void GoodParallelEfficiencyHasNoWarningSign()
    {
        var stmt = new StatementResult
        {
            StatementText = "SELECT 1;",
            DegreeOfParallelism = 4,
            QueryTime = new QueryTimeResult { CpuTimeMs = 3400, ElapsedTimeMs = 1000 }
        };

        HeadlessUi.Run(() =>
        {
            var line = Assert.Single(TriageLines(Show(Of(stmt))));

            Assert.Equal("80% parallel efficiency", line);
        });
    }

    /// <summary>
    /// A warning hanging off an operator counts towards the header's chips exactly as a statement
    /// warning does. The report keeps them in two sections. The analyzer grades this fixture's
    /// lookup Info (#678), so the test raises that one operator warning to Critical on the model:
    /// the statement's own warning list stays empty, and the chip can only appear by walking the
    /// operator tree.
    /// </summary>
    [Fact]
    public void AnOperatorsCriticalFindingReachesTheCardHeader()
    {
        var result = Analyze(GoldenPlan);
        Assert.Empty(result.Statements[0].Warnings);
        OperatorWarning(result.Statements[0].OperatorTree!, "Key Lookup").Severity = "Critical";

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));

            Assert.Contains("1 critical", HeaderTexts(panel));
            Assert.Contains("Key Lookup", AllText(panel));
        });
    }

    /// <summary>
    /// Up to three statements the reader is reading a report, and every card opens. Past that they
    /// are scrolling a list and want the titles first.
    /// </summary>
    [Fact]
    public void CardsOpenExpandedUntilThereAreTooManyToRead()
    {
        HeadlessUi.Run(() =>
        {
            Assert.All(Expanders(WithStatements(3)), e => Assert.True(e.IsExpanded));
            Assert.All(Expanders(WithStatements(4)), e => Assert.False(e.IsExpanded));
        });
    }

    /// <summary>
    /// #651: a count excludes suppressed warnings, so the statement's chips must not count them.
    /// The warnings themselves still appear as findings. The fixture's one live finding is an
    /// Info-grade Key Lookup (#678), so with two suppressed Critical warnings added the only way a
    /// critical chip can appear is by counting the suppressed ones.
    /// </summary>
    [Fact]
    public void TheStatementChipsDoNotCountSuppressedWarnings()
    {
        var result = Analyze(GoldenPlan);
        foreach (var type in new[] { "Suppressed Alpha", "Suppressed Beta" })
        {
            result.Statements[0].Warnings.Add(new WarningResult
            {
                Type = type,
                Severity = "Critical",
                Message = "message",
                IsSuppressed = true,
                SuppressionReason = "accepted"
            });
        }

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));
            var header = HeaderTexts(panel);

            Assert.DoesNotContain(header, t => t.EndsWith(" critical"));
            Assert.Contains("1 info", header);
            Assert.Contains("Suppressed Alpha", AllText(panel));
            Assert.Contains("suppressed: accepted", AllText(panel));
        });
    }

    /// <summary>A statement whose only finding is suppressed counts as clean, and still shows it.</summary>
    [Fact]
    public void AStatementWithOnlySuppressedFindingsSaysNothingIsFlagged()
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.Warnings.Add(new WarningResult
        {
            Severity = "Critical",
            Type = "Accepted finding",
            Message = "something",
            IsSuppressed = true
        });

        HeadlessUi.Run(() =>
        {
            var panel = Show(Of(stmt));
            var texts = Texts(panel);

            Assert.Single(texts, t => t == "nothing flagged");
            Assert.Contains("nothing flagged", HeaderTexts(panel));
            Assert.DoesNotContain(texts, t => t.EndsWith(" critical"));
            Assert.Contains("Accepted finding", texts);
            Assert.Contains("suppressed", texts);
        });
    }

    /// <summary>
    /// With one statement the strip's counts would be that statement's counts, so the card says
    /// them and the strip does not. The strip also drops the list of finding types: the finding
    /// titles below it say the same.
    /// </summary>
    [Fact]
    public void TheHeaderStripLeavesOneStatementsCountsToItsCard()
    {
        var result = Analyze(GoldenPlan);
        result.Summary.WarningTypes = new List<string> { "A listed type" };

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));
            var strip = StripTexts(panel);

            Assert.Contains("SQL Server 16.0.4222.2", strip);
            Assert.Contains("actual stats", strip);
            Assert.DoesNotContain("1 statement", strip);
            Assert.DoesNotContain("1 info", strip);
            Assert.DoesNotContain("A listed type", strip);
            // The fixture's one finding is an Info-grade Key Lookup (#678).
            Assert.Single(Texts(panel), t => t == "1 info");
            Assert.Contains("1 info", HeaderTexts(panel));
        });
    }

    [Fact]
    public void OneStatementWithNothingFlaggedSaysSoOnceInItsHeader()
    {
        HeadlessUi.Run(() =>
        {
            var panel = Show(Of(new StatementResult { StatementText = "SELECT 1;" }));

            Assert.Single(Texts(panel), t => t == "nothing flagged");
            Assert.Contains("nothing flagged", HeaderTexts(panel));
        });
    }

    [Fact]
    public void OneStatementWithOnlyInfoFindingsCountsThemOnceInItsHeader()
    {
        HeadlessUi.Run(() =>
        {
            var panel = Warned("Info", "Info");

            Assert.Single(Texts(panel), t => t == "2 info");
            Assert.Contains("2 info", HeaderTexts(panel));
            Assert.DoesNotContain("nothing flagged", Texts(panel));
        });
    }

    /// <summary>With several statements the strip carries the totals, and the cards add no info or
    /// "nothing flagged" chip of their own.</summary>
    [Fact]
    public void SeveralStatementsKeepTheirTotalsInTheStrip()
    {
        var first = new StatementResult { StatementText = "SELECT 1;" };
        first.Warnings.Add(new WarningResult { Severity = "Critical", Type = "A", Message = "something" });
        first.Warnings.Add(new WarningResult { Severity = "Info", Type = "B", Message = "something" });
        var second = new StatementResult { StatementText = "SELECT 2;" };
        second.Warnings.Add(new WarningResult { Severity = "Warning", Type = "C", Message = "something" });

        HeadlessUi.Run(() =>
        {
            var panel = Show(Of(first, second));
            var strip = StripTexts(panel);

            Assert.Contains("2 statements", strip);
            Assert.Contains("1 critical", strip);
            Assert.Contains("1 warning", strip);
            Assert.Contains("1 info", strip);
            Assert.Single(Texts(panel), t => t == "1 info");

            var clean = Show(Of(
                new StatementResult { StatementText = "SELECT 1;" },
                new StatementResult { StatementText = "SELECT 2;" }));

            Assert.Single(Texts(clean), t => t == "nothing flagged");
            Assert.Contains("nothing flagged", StripTexts(clean));
        });
    }

    /// <summary>
    /// Past the ceiling the cards start closed and hide the finding titles, so the strip lists the
    /// finding types and each card counts its info findings. At the ceiling neither does.
    /// </summary>
    [Fact]
    public void PastTheCeilingTheStripListsTheTypesAndTheCardsCountTheirInfoFindings()
    {
        static AnalysisResult WithFindings(int count)
        {
            var statements = Enumerable.Range(0, count)
                .Select(i => new StatementResult { StatementText = $"SELECT {i};" })
                .ToArray();
            statements[0].Warnings.Add(new WarningResult { Severity = "Info", Type = "A listed type", Message = "m" });
            var result = Result(statements);
            result.Summary.WarningTypes = new List<string> { "A listed type" };
            return result;
        }

        HeadlessUi.Run(() =>
        {
            var closed = Show(AdviceContentBuilder.Build("", WithFindings(4)));

            Assert.Contains("Finding types", StripTexts(closed));
            Assert.Contains("A listed type", StripTexts(closed));
            Assert.Single(HeaderTexts(closed), t => t == "1 info");
            Assert.DoesNotContain("nothing flagged", HeaderTexts(closed));

            var open = Show(AdviceContentBuilder.Build("", WithFindings(3)));

            Assert.DoesNotContain("Finding types", StripTexts(open));
            Assert.DoesNotContain("A listed type", StripTexts(open));
            Assert.DoesNotContain("1 info", HeaderTexts(open));
        });
    }

    [Fact]
    public void TheFindingsLabelDoesNotRepeatTheCount()
    {
        HeadlessUi.Run(() =>
        {
            var texts = Texts(Warned("Critical", "Warning"));

            Assert.Contains("Findings", texts);
            Assert.DoesNotContain("2 findings", texts);
        });
    }

    /// <summary>A double click on a closed card's first line opens the card and leaves it open.</summary>
    [Fact]
    public void ADoubleClickOnAClosedCardsFirstLineLeavesItOpen()
    {
        HeadlessUi.Run(() =>
        {
            var panel = AdviceContentBuilder.Build("", Result(
                new StatementResult { StatementText = "SELECT something_long_enough FROM t;" }));
            var window = new Window { Content = panel, Width = 900, Height = 600 };
            window.Show();
            window.UpdateLayout();
            try
            {
                var expander = Expanders(panel).Single();
                expander.IsExpanded = false;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var line = Assert.Single(((Control)expander.Header!).GetLogicalDescendants()
                    .OfType<SelectableTextBlock>(), b => b.Text == "SELECT something_long_enough FROM t;");
                var point = line.TranslatePoint(new Point(3, line.Bounds.Height / 2), window)!.Value;

                for (var click = 0; click < 2; click++)
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();

                    Assert.True(expander.IsExpanded);
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>The pane's own colours are theme tokens, and each brush has its token's colour.</summary>
    [Theory]
    [InlineData("HeaderBrush", "InsightWaitsBrush")]
    [InlineData("InfoBrush", "InfoBrush")]
    [InlineData("CodeBrush", "InsightParamsBrush")]
    [InlineData("OperatorBrush", "PlanOperatorBrush")]
    [InlineData("SqlKeywordBrush", "SqlKeywordBrush")]
    [InlineData("SeparatorBrush", "DividerBrush")]
    [InlineData("CardBackgroundBrush", "TriageBackgroundBrush")]
    [InlineData("LinkBrush", "LinkBrush")]
    public void ThePanesColoursComeFromTheTheme(string field, string token)
    {
        HeadlessUi.Run(() =>
        {
            var brush = (ISolidColorBrush)typeof(AdviceContentBuilder)
                .GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

            Assert.True(Application.Current!.TryGetResource(token, null, out var resource), token);
            Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(resource).Color, brush.Color);
        });
    }

    /// <summary>
    /// A closed card shows the statement's first line, so it can be told apart from the others. An
    /// open card shows the whole statement under the header, so the line is hidden.
    /// </summary>
    [Fact]
    public void TheQueryPreviewShowsOnlyWhileTheCardIsClosed()
    {
        HeadlessUi.Run(() =>
        {
            var expander = Expanders(WithStatements(1)).Single();
            var preview = ((Control)expander.Header!).GetLogicalDescendants().OfType<SelectableTextBlock>()
                .Single(b => b.Text == "SELECT 0;");

            Assert.True(expander.IsExpanded);
            Assert.False(preview.IsVisible);

            expander.IsExpanded = false;
            Assert.True(preview.IsVisible);

            expander.IsExpanded = true;
            Assert.False(preview.IsVisible);

            // Past the ceiling the cards start closed, and so with the line showing.
            var closed = Expanders(WithStatements(4)).First();
            Assert.True(((Control)closed.Header!).GetLogicalDescendants().OfType<SelectableTextBlock>()
                .Single(b => b.Text == "SELECT 0;").IsVisible);
        });
    }

    /// <summary>
    /// The facts about a finding are separate texts with space between them, not one string with
    /// separator characters, and the operator's "Node N" is still a link in its own text.
    /// </summary>
    [Fact]
    public void TheFindingTagsAreSeparateTextsAndTheNodeStaysALink()
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.Warnings.Add(new WarningResult
        {
            Severity = "Warning",
            Type = "Some finding",
            Message = "something",
            Operator = "Hash Match",
            NodeId = 7,
            Source = "SqlServer",
            IsLegacy = true,
            MaxBenefitPercent = 50
        });

        HeadlessUi.Run(() =>
        {
            var clicked = new List<int>();
            var panel = Show(AdviceContentBuilder.Build("", Result(stmt), link => clicked.Add(link.NodeId)));
            var texts = Texts(panel);

            Assert.Contains("Hash Match (Node 7)", texts);
            Assert.Contains("SQL Server", texts);
            Assert.Contains("legacy", texts);
            Assert.Contains("up to 50.0% benefit", texts);
            Assert.DoesNotContain(texts, t => t.Contains('·'));

            var tag = panel.GetLogicalDescendants().OfType<SelectableTextBlock>()
                .Single(b => b.Inlines?.Text == "Hash Match (Node 7)");
            Assert.True(AdviceContentBuilder.TryActivateNodeLink(tag, "Hash Match (".Length));
            Assert.Equal(new[] { 7 }, clicked);
        });
    }

    /// <summary>
    /// The block under the statement says what the header's chips and the findings do not. With
    /// only counts to give, there is no block.
    /// </summary>
    [Fact]
    public void TheTriageBlockDoesNotRepeatTheCounts()
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        stmt.Warnings.Add(new WarningResult { Severity = "Critical", Type = "Sort Spill", Message = "spilled" });
        stmt.MissingIndexes.Add(new MissingIndexResult { Table = "dbo.t", CreateStatement = "CREATE INDEX i ON dbo.t (c);" });

        HeadlessUi.Run(() =>
        {
            var panel = Show(Of(stmt));
            var texts = Texts(panel);

            Assert.Single(texts, t => t == "1 critical");
            Assert.Single(texts, t => t == "1 missing index");
            Assert.DoesNotContain(texts, t => t.Contains("spill warning") || t.Contains("missing index suggestion"));
            // The statement's SQL ground and the findings are all that sit between header and body.
            Assert.Empty(TriageLines(panel));
        });

        stmt.WaitStats.Add(new WaitStatResult { WaitType = "PAGEIOLATCH_SH", WaitTimeMs = 500 });
        stmt.QueryTime = new QueryTimeResult { ElapsedTimeMs = 1000, CpuTimeMs = 500 };

        HeadlessUi.Run(() =>
        {
            var line = Assert.Single(TriageLines(Show(Of(stmt))));
            Assert.StartsWith("I/O bound", line);
        });
    }

    /// <summary>
    /// #540: the context facts are labelled rows, not chips. A user held the pane against the
    /// old report and named this section as the readable one — seven neutral facts in identical
    /// pills gave the reader a row to decode where the report had a block to scan. Pinned here:
    /// the facts read as label-and-value rows, and the only pills left from the context are the
    /// settings that deviate, because popping out of a row is the one job a pill has.
    /// </summary>
    [Fact]
    public void TheContextFactsAreLabelledRowsAndOnlyOutliersStayChips()
    {
        var result = Analyze(GoldenPlan);
        // Small numbers on purpose: N0 grouping is culture-dependent and this test is not
        // about separators.
        result.ServerContext = new ServerContextResult
        {
            ServerName = "ASIDELL",
            Edition = "Developer Edition (64-bit)",
            ProductVersion = "16.0.4135.4",
            CpuCount = 16,
            PhysicalMemoryMB = 512,
            MaxDop = 8,
            CostThresholdForParallelism = 50,
            MaxServerMemoryMB = 400,
            Database = new DatabaseContextResult
            {
                Name = "StackOverflow",
                CompatibilityLevel = 160,
                CollationName = "SQL_Latin1_General_CP1_CI_AS",
                ReadCommittedSnapshot = true,
                AutoCreateStats = true,
                AutoUpdateStats = true
            }
        };

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));
            var text = AllText(panel);

            Assert.Contains("Hardware", text);
            Assert.Contains("16 CPUs, 512 MB RAM", text);
            Assert.Contains("MAXDOP 8, cost threshold 50, max memory 400 MB", text);
            Assert.Contains("StackOverflow (compat 160, SQL_Latin1_General_CP1_CI_AS)", text);

            /* Chips are the pane's only CornerRadius-10 Borders (cards and the strip are 6).
               RCSI deviates, so it stays a pill; the neutral facts must not be in one. */
            var chipTexts = panel.GetLogicalDescendants().OfType<Border>()
                .Where(b => b.CornerRadius == new CornerRadius(10))
                .Select(b => (b.Child as SelectableTextBlock)?.Text)
                .ToList();
            Assert.Contains("RCSI ON", chipTexts);
            var title = Assert.Single(StripTexts(panel), t => t.StartsWith("ASIDELL"));
            Assert.StartsWith("ASIDELL, ", title);
            Assert.DoesNotContain("—", title);
            Assert.DoesNotContain(chipTexts, t => t != null && t.Contains("MAXDOP"));
            Assert.DoesNotContain(chipTexts, t => t != null && t.Contains("compat"));

            /* The press-anywhere test's fixture has no ServerContext, so these rows are the one
               set of blocks it never sees — assert the backfilled background here or the pane's
               documented glyph-only hit-test trap re-opens exactly where this test looks. */
            Assert.All(
                panel.GetLogicalDescendants().OfType<SelectableTextBlock>(),
                b => Assert.NotNull(b.Background));
        });
    }

    /// <summary>
    /// The statement keeps the pane's SQL colouring inside the card — the same highlighter, not a
    /// second one — and stays one selectable block, so a drag still takes the whole query (#503).
    /// </summary>
    [Fact]
    public void TheStatementKeepsItsSyntaxColouringAndItsSelection()
    {
        var result = Analyze(GoldenPlan);

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));

            var sql = panel.GetLogicalDescendants().OfType<SelectableTextBlock>()
                .First(b => b.Inlines?.Text?.Contains("Eggs McLaren") == true);

            sql.SelectAll();
            Assert.Contains("SELECT", sql.SelectedText);
            Assert.Contains("WHERE", sql.SelectedText);

            var runs = sql.Inlines!.OfType<Run>().ToList();
            var keyword = runs.First(r => r.Text == "SELECT");
            var identifier = runs.First(r => r.Text == "Eggs");
            Assert.NotEqual(keyword.Foreground, identifier.Foreground);
        });
    }

    /// <summary>
    /// Every text block in the card pane takes a press anywhere in its rectangle, the Expander
    /// headers included (#503 follow-up).
    ///
    /// <para>A block with no background is only hit-testable where its glyphs rendered, so a press
    /// in the padding starts no selection at all. The card view nests blocks in shapes the old
    /// hand-rolled walk did not know — a Border around an Expander, an Expander's header — which is
    /// why that walk is now a logical-tree one. Asserted over the logical tree rather than by
    /// mirroring the production traversal: a mirror shares its blind spots.</para>
    /// </summary>
    [Fact]
    public void EveryTextBlockInACardTakesAPressAnywhereInItsRectangle()
    {
        var result = Analyze("excellent-parallel-spill.sqlplan");

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result));

            var blocks = panel.GetLogicalDescendants().OfType<SelectableTextBlock>().ToList();
            Assert.True(blocks.Count >= 20, $"fixture should fill a card, got {blocks.Count}");
            Assert.All(blocks, b => Assert.NotNull(b.Background));

            // The header lives on the Expander, not in its content — the shape the old walk missed.
            var header = Assert.IsAssignableFrom<Control>(Expanders(panel).First().Header);
            Assert.All(
                header.GetSelfAndLogicalDescendants().OfType<SelectableTextBlock>(),
                b => Assert.NotNull(b.Background));
        });
    }

    /// <summary>
    /// The card is one surface. Fluent fills an Expander's header row with a surface of its own,
    /// which on a card ground reads as a second panel inside the first, so the resting fill is
    /// cleared through the theme's own key. Asserted against the realised header rather than the
    /// override, because the thing that breaks is Avalonia renaming the key — at which point the
    /// override silently does nothing and only the header shows it.
    /// </summary>
    [Fact]
    public void TheCardHeaderDoesNotPaintASecondSurfaceOverTheCard()
    {
        HeadlessUi.Run(() =>
        {
            var expander = Expanders(WithStatements(1)).Single();

            var header = expander.GetVisualDescendants()
                .OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .First();

            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(header.Background).Color);
        });
    }

    /// <summary>
    /// "Node N" inside a card is a link, the same as it was in the report. The wiring runs over the
    /// finished pane, so nesting findings inside cards is exactly where it would have been lost.
    /// </summary>
    [Fact]
    public void NodeReferencesInsideACardAreStillLinks()
    {
        var result = Analyze(GoldenPlan);

        HeadlessUi.Run(() =>
        {
            var panel = Show(AdviceContentBuilder.Build("", result, _ => { }));

            var links = panel.GetLogicalDescendants().OfType<SelectableTextBlock>()
                .SelectMany(b => b.Inlines is { } inlines ? inlines.OfType<Run>() : Enumerable.Empty<Run>())
                .Where(r => r.TextDecorations == TextDecorations.Underline)
                .ToList();

            Assert.Contains(links, r => r.Text != null && r.Text.StartsWith("Node "));
        });
    }

    /// <summary>
    /// #744: the mapper already ends a warning's operator text with "(Node N)", and the card
    /// tag added the node again, printing "Key Lookup on ... (Node 7) (Node 7)". The tag shows
    /// the node once, and still adds it when the operator text arrives without one.
    /// </summary>
    [Fact]
    public void ACardTagShowsTheNodeOnce()
    {
        var result = Analyze(GoldenPlan);

        HeadlessUi.Run(() =>
        {
            var tags = Show(AdviceContentBuilder.Build("", result)).GetLogicalDescendants()
                .OfType<SelectableTextBlock>()
                .Select(b => b.Text ?? "")
                .Where(t => t.StartsWith("Key Lookup") && t.Contains("(Node"))
                .ToList();

            Assert.NotEmpty(tags);
            Assert.All(tags, t =>
                Assert.Single(System.Text.RegularExpressions.Regex.Matches(t, @"\(Node \d+\)")));
        });

        var bare = new StatementResult { StatementText = "SELECT 1;" };
        bare.Warnings.Add(new WarningResult
        {
            Severity = "Warning",
            Type = "Some finding",
            Message = "something",
            Operator = "Hash Match",
            NodeId = 7
        });
        var bareResult = new AnalysisResult { Summary = new AnalysisSummary { TotalStatements = 1 } };
        bareResult.Statements.Add(bare);

        HeadlessUi.Run(() =>
        {
            var text = AllText(Show(AdviceContentBuilder.Build("", bareResult)));

            Assert.Contains("Hash Match (Node 7)", text);
            Assert.DoesNotContain("(Node 7) (Node 7)", text);
        });
    }

    // ---------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------

    [Fact]
    public void AClosedCardsPreviewSkipsTheSeparatorsInFrontOfTheStatement()
    {
        HeadlessUi.Run(() =>
        {
            var panel = Show(Of(
                new StatementResult { StatementText = ";\r\n\r\n    /* a scan */\r\n    SELECT 1", EstimatedCost = 1 },
                new StatementResult { StatementText = " ;\n;\n", EstimatedCost = 1 }));
            var expanders = Expanders(panel);

            Assert.Contains("/* a scan */", Texts((Control)expanders[0].Header!));
            Assert.Equal(["Statement 2", "cost 1"],
                Texts((Control)expanders[1].Header!).Select(t => t.Split('.')[0]).ToList());
        });
    }

    [Fact]
    public void ACardsTitleHasTheSameRoomAboveItAsItsLastLineHasBelow()
    {
        var result = Analyze("exec_stored_procedure_plan.sqlplan");

        HeadlessUi.Run(() =>
        {
            var expanders = Expanders(Show(AdviceContentBuilder.Build("", result)));
            Assert.DoesNotContain(HeaderTexts(Show(AdviceContentBuilder.Build("", result))), t => t == ";");

            foreach (var expander in expanders)
            {
                var header = (StackPanel)expander.Header!;
                var button = header.FindAncestorOfType<Avalonia.Controls.Primitives.ToggleButton>()!;
                var title = header.Children[0];
                // The last thing drawn: the preview, else the last chips, without the room under them.
                Control last = header.Children[^1];
                if (last is WrapPanel chips)
                    last = chips.Children[^1];

                var above = title.TranslatePoint(default, button)!.Value.Y;
                var below = button.Bounds.Height - last.TranslatePoint(new Point(0, last.Bounds.Height), button)!.Value.Y;
                Assert.True(above >= 6, $"{((SelectableTextBlock)title).Text}: {above:0.#} above");
                Assert.InRange(below - above, -1.5, 1.5);
            }
        });
    }

    private static AnalysisResult Analyze(string planFile) =>
        ResultMapper.Map(PlanTestHelper.LoadAndAnalyze(planFile), planFile);

    /// <summary>The one warning of the named type anywhere in the operator tree.</summary>
    private static WarningResult OperatorWarning(OperatorResult root, string type)
    {
        static IEnumerable<OperatorResult> Walk(OperatorResult node) =>
            new[] { node }.Concat(node.Children.SelectMany(Walk));

        return Assert.Single(Walk(root).SelectMany(n => n.Warnings), w => w.Type == type);
    }

    /// <summary>A statement carrying one finding per severity named.</summary>
    private static StackPanel Warned(params string[] severities)
    {
        var stmt = new StatementResult { StatementText = "SELECT 1;" };
        foreach (var severity in severities)
            stmt.Warnings.Add(new WarningResult
            {
                Severity = severity,
                Type = severity + " finding",
                Message = "something"
            });

        return Show(Of(stmt));
    }

    private static AnalysisResult Result(params StatementResult[] statements)
    {
        var result = new AnalysisResult { Summary = new AnalysisSummary { TotalStatements = statements.Length } };
        result.Statements.AddRange(statements);
        return result;
    }

    private static StackPanel Of(params StatementResult[] statements) =>
        AdviceContentBuilder.Build("", Result(statements));

    private static StackPanel WithStatements(int count)
    {
        var result = new AnalysisResult { Summary = new AnalysisSummary { TotalStatements = count } };
        for (int i = 0; i < count; i++)
            result.Statements.Add(new StatementResult { StatementText = $"SELECT {i};" });
        return Show(AdviceContentBuilder.Build("", result));
    }

    private static List<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<SelectableTextBlock>()
            .Select(b => b.Inlines?.Text ?? b.Text ?? "")
            .ToList();

    /// <summary>The header strip is the pane's first child; the statement cards follow it.</summary>
    private static List<string> StripTexts(StackPanel panel) => Texts((Control)panel.Children[0]);

    /// <summary>The texts in the statement cards' own headers.</summary>
    private static List<string> HeaderTexts(StackPanel panel) =>
        Expanders(panel).SelectMany(e => Texts((Control)e.Header!)).ToList();

    /// <summary>The lines of the triage block, told apart by its corner and its own ground.</summary>
    private static List<string> TriageLines(StackPanel panel) =>
        panel.GetLogicalDescendants().OfType<Border>()
            .Where(b => b.CornerRadius == new CornerRadius(6)
                && b.Background is ISolidColorBrush ground && ground.Color == Color.Parse("#1A2233"))
            .SelectMany(Texts)
            .ToList();

    private static List<Expander> Expanders(StackPanel panel) =>
        panel.GetLogicalDescendants().OfType<Expander>().ToList();

    private static string AllText(StackPanel panel) => string.Join("\n", Texts(panel));

    /// <summary>Selection and layout need a laid-out control attached to a TopLevel.</summary>
    private static StackPanel Show(StackPanel panel)
    {
        var window = new Window { Content = panel, Width = 1000, Height = 700 };
        window.Show();
        window.UpdateLayout();
        return panel;
    }

    /// <summary>
    /// The report's numbers are formatted against the current culture, so the golden has to be
    /// compared against a fixed one or it pins the machine that wrote it.
    /// </summary>
    private static T InInvariantCulture<T>(Func<T> format)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return format();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string GoldenPath(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "PlanViewer.Core.Tests.csproj")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "Golden", name);
    }
}
