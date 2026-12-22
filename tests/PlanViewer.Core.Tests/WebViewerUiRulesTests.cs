using System.Globalization;
using System.Text.RegularExpressions;

namespace PlanViewer.Core.Tests;

/// <summary>
/// What the web viewer shows and how it is styled. PlanViewer.Web is not referenced by this project,
/// so these read its markup and stylesheet as text.
/// </summary>
public class WebViewerUiRulesTests
{
    [Theory]
    [InlineData(".warning-row")]
    [InlineData(".warning-fix")]
    [InlineData(".severity")]
    public void WarningRows_HaveNoColouredLeftEdge(string selector)
    {
        Assert.DoesNotContain("border-left", Rule(Css(), selector));
        Assert.DoesNotContain("border-left-color", Css());
    }

    [Theory]
    [InlineData("critical")]
    [InlineData("warning")]
    [InlineData("info")]
    public void TheSeverityWord_IsColouredPerSeverity_AndReadsOnTheRow(string severity)
    {
        var css = Css();
        var ink = Colour(css, Declaration(Rule(css, $".warning-row.{severity} .severity"), "color"));
        var ground = Colour(css, Declaration(Rule(css, ".warning-row"), "background"));

        AssertReads(ink, ground);
    }

    [Fact]
    public void NothingIsSetInCapitals()
    {
        Assert.DoesNotContain("text-transform: uppercase", Css());
        Assert.Contains(">Legacy</span>", Source("Pages", "WarningsStrip.razor"));
    }

    [Fact]
    public void ThePropertiesPanelEdge_IsNeutral()
    {
        Assert.Equal("1px solid var(--border)", Declaration(Rule(Css(), ".properties-panel"), "border-left"));
    }

    [Fact]
    public void FooterLinks_AreSpacedApart_NotDotted()
    {
        var layout = Source("Layout", "MainLayout.razor");

        Assert.DoesNotContain("&middot;", layout);
        Assert.DoesNotContain("footer-sep", layout + Css());
        Assert.NotEqual("", Declaration(Rule(Css(), ".footer-links"), "gap"));
    }

    [Fact]
    public void TheShareButtons_NameWhatTheyDo()
    {
        var page = Source("Pages", "Index.razor");

        Assert.Contains("@onclick=\"AdvanceSharePhase\">Review and Share</button>", page);
        Assert.Contains("@(isSharing ? \"Sharing...\" : \"Share Plan\")", page);
    }

    [Theory]
    [InlineData("MissingIndexes", "indexes", "No missing index suggestions")]
    [InlineData("Parameters", "params", "No parameters")]
    public void AnInsightCardWithNothingToShow_IsNotDrawn(string collection, string card, string emptyText)
    {
        var panel = Source("Pages", "InsightsPanel.razor");

        Assert.Matches($@"@if \(Stmt\.{collection}\.Count > 0\)\s*\{{\s*<div class=""insight-card {card}"">", panel);
        Assert.DoesNotContain(emptyText, panel);
    }

    [Fact]
    public void AnEstimatedPlan_GetsNoWaitStatsCard_AndAnActualOneStillSaysWhyItIsEmpty()
    {
        var panel = Source("Pages", "InsightsPanel.razor");

        Assert.Matches(@"@if \(!isEstimatedRuntime \|\| Stmt\.WaitStats\.Count > 0\)\s*\{\s*<details class=""insight-card waits", panel);
        Assert.DoesNotContain("Estimated plan: no wait stats", panel);
        Assert.Contains("\"No waits recorded\" : \"No wait stats in this plan\"", panel);
    }

    [Theory]
    [InlineData(".warning-msg")]
    [InlineData(".warning-fix")]
    [InlineData(".prop-warning-msg")]
    public void WarningText_KeepsItsLineBreaks(string selector)
    {
        Assert.Equal("pre-line", Declaration(Rule(Css(), selector), "white-space"));
    }

    [Theory]
    [InlineData(".header-content")]
    [InlineData(".header-nav")]
    public void TheHeader_WrapsInsteadOfScrollingThePage(string selector)
    {
        Assert.Equal("wrap", Declaration(Rule(Css(), selector), "flex-wrap"));
    }

    [Theory]
    [InlineData(".warn-count-badge.critical")]
    [InlineData(".warn-count-badge.warning")]
    [InlineData(".warn-count-badge.info")]
    [InlineData(".stmt-tab-warns")]
    [InlineData(".prop-warn-count")]
    [InlineData(".prop-warn-count.critical")]
    [InlineData(".prop-warn-count.warning")]
    [InlineData(".prop-warn-count.info")]
    public void WhiteDigits_ReadOnTheirBadge(string selector)
    {
        var css = Css();

        AssertReads("#ffffff", Colour(css, Declaration(Rule(css, selector), "background")));
    }

    [Theory]
    [InlineData(".warn-legacy")]
    [InlineData(".warn-benefit")]
    public void AGreyTag_ReadsOnItsOwnShade(string selector)
    {
        var css = Css();
        var tag = Rule(css, selector);

        var shade = Regex.Match(Declaration(tag, "background"), @"^rgba\(0, 0, 0, (0\.\d+)\)$");
        Assert.True(shade.Success, $"{selector} is not shaded with black over the white row");
        var level = (int)Math.Round(255 * (1 - double.Parse(shade.Groups[1].Value, CultureInfo.InvariantCulture)));

        AssertReads(Colour(css, Declaration(tag, "color")), $"#{level:x2}{level:x2}{level:x2}");
    }

    [Theory]
    [InlineData(".warning-op")]
    [InlineData(".spill-tag")]
    [InlineData(".stmt-tab-cost, .stmt-tab-time")]
    [InlineData(".tab.active")]
    [InlineData(".stmt-tab.active")]
    public void SmallTextOnWhite_Reads(string selector)
    {
        var css = Css();

        AssertReads(Colour(css, Declaration(Rule(css, selector), "color")), Colour(css, "var(--bg)"));
    }

    [Theory]
    [InlineData(".tab")]
    [InlineData(".stmt-tab")]
    public void HoveringTheSelectedTab_DoesNotRecolourIt(string tab)
    {
        var css = Css();

        Assert.DoesNotContain($"\n{tab}:hover", css);
        Rule(css, $"{tab}:not(.active):hover");
    }

    [Theory]
    [InlineData("critical")]
    [InlineData("warning")]
    [InlineData("info")]
    public void APanelWarningName_HasTheColourItHasInTheList(string severity)
    {
        var css = Css();

        Assert.Equal(
            Declaration(Rule(css, $".warning-row.{severity} .severity"), "color"),
            Declaration(Rule(css, $".prop-warning.{severity} .prop-warning-type"), "color"));
        Assert.Equal("", Declaration(Rule(css, ".prop-warning-type"), "color"));
        Assert.Contains("class=\"prop-warning @w.Severity.ToString().ToLowerInvariant()\"",
            Source("Pages", "OperatorPropertiesPanel.razor"));
    }

    [Fact]
    public void AClosedCard_DoesNotStretchIntoAnEmptyBox()
    {
        Assert.Equal("start", Declaration(Rule(Css(), "details.insight-card"), "align-self"));
    }

    [Fact]
    public void OnANarrowScreen_NoInsightCardSpansASecondColumn()
    {
        var css = Css();
        var narrow = css[css.IndexOf("@media (max-width: 600px)", StringComparison.Ordinal)..];

        Assert.Matches(@"\.insight-card\.params,\s*\.insight-card\.waits\.has-items \{\s*grid-column: auto;", narrow);
    }

    private static void AssertReads(string ink, string ground)
    {
        var ratio = (Math.Max(Luminance(ink), Luminance(ground)) + 0.05)
            / (Math.Min(Luminance(ink), Luminance(ground)) + 0.05);

        Assert.True(ratio >= 4.5, $"{ink} on {ground}: {ratio:N2}:1");
    }

    /// <summary>The body of the rule whose whole selector is <paramref name="selector"/>.</summary>
    private static string Rule(string css, string selector)
    {
        var match = Regex.Match(css, $@"(?m)^{Regex.Escape(selector)} \{{([^}}]*)\}}");
        Assert.True(match.Success, $"app.css has no rule for {selector}");
        return match.Groups[1].Value;
    }

    private static string Declaration(string body, string property)
    {
        var match = Regex.Match(body, $@"(?<![\w-]){Regex.Escape(property)}:\s*([^;]+);");
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    /// <summary>A six digit colour, followed through any var() to the token that holds it.</summary>
    private static string Colour(string css, string value)
    {
        while (Regex.Match(value, @"^var\((--[\w-]+)\)$") is { Success: true } token)
            value = Declaration(css, token.Groups[1].Value);

        Assert.Matches("^#[0-9a-fA-F]{6}$", value);
        return value;
    }

    private static double Luminance(string colour)
    {
        double Channel(int at)
        {
            var c = int.Parse(colour.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }

    private static string Css() => Source("wwwroot", "css", "app.css");

    private static string Source(params string[] parts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "PlanViewer.sln")))
            current = current.Parent;
        Assert.True(current is not null, "PlanViewer.sln was not found above the test output directory.");

        return File.ReadAllText(Path.Combine([current!.FullName, "src", "PlanViewer.Web", .. parts]))
            .Replace("\r\n", "\n");
    }
}
