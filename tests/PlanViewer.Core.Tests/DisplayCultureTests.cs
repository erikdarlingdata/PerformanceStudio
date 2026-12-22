using System.Globalization;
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
