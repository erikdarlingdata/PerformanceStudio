using System.Globalization;
using System.Text.RegularExpressions;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

public class DisplayCultureTests
{
    [Theory]
    [InlineData("th-TH")]
    [InlineData("fa-IR")]
    [InlineData("ar-SA")]
    public void DatesUseTheGregorianCalendar(string name)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(name);
            var time = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

            Assert.Equal("2026-12-21", TimeDisplayHelper.FormatForDisplay(time, null, "yyyy-MM-dd"));
            Assert.Contains("Generated: 2026-", ReproScriptBuilder.BuildReproScript("SELECT 1", null, null, null,
                clock: new At(time)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    /* A year-first pattern reads the same everywhere. A short label follows the culture's own
       separators, on the Gregorian calendar. */
    [Theory]
    [InlineData("fi-FI")]
    [InlineData("th-TH")]
    [InlineData("fa-IR")]
    public void YearFirstPatternsAreInvariant_AndShortLabelsAreTheCultures(string name)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            var culture = new CultureInfo(name);
            CultureInfo.CurrentCulture = culture;
            var time = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
            var day = Regex.Escape(culture.DateTimeFormat.DateSeparator);
            var clock = Regex.Escape(culture.DateTimeFormat.TimeSeparator);

            Assert.Matches(@"^2026-12-21 \d\d:\d\d$", TimeDisplayHelper.FormatForDisplay(time, null));
            Assert.Matches($@"^12{day}21 \d\d{clock}\d\d$", TimeDisplayHelper.FormatForDisplay(time, null, "MM/dd HH:mm"));
            Assert.Matches(@"Generated: 2026-12-21 \d\d:\d\d:\d\d",
                ReproScriptBuilder.BuildReproScript("SELECT 1", null, null, null, clock: new At(time)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void AGregorianCultureIsLeftAsItIs()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Same(CultureInfo.CurrentCulture, TimeDisplayHelper.Culture);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private sealed class At(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc);
    }
}
