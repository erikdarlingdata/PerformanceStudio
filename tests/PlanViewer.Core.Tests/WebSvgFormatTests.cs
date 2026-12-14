using System.Globalization;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The web viewer writes plan connectors as SVG attributes. A browser sets the culture in Blazor
/// WASM, and a decimal comma is not a valid SVG length, so the numbers must not follow it. The
/// helper source is compiled into this project (see the csproj).
/// </summary>
public class WebSvgFormatTests
{
    private static void UnderCulture(string name, Action action)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(name);
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("ru-RU")]
    [InlineData("en-US")]
    public void SvgCoordinate_UsesADecimalPoint_InEveryCulture(string culture)
    {
        UnderCulture(culture, () =>
        {
            Assert.Equal("64.5", PlanViewFormat.SvgCoordinate(64.5));
            Assert.Equal("190.0", PlanViewFormat.SvgCoordinate(190));
            Assert.Equal("1234.6", PlanViewFormat.SvgCoordinate(1234.56));
        });
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public void ConnectorStyle_IsValidCss_InEveryCulture(string culture)
    {
        UnderCulture(culture, () =>
        {
            Assert.Equal("stroke-width: 1.5", PlanViewFormat.ConnectorStyle(1.5));
            Assert.Equal("stroke-width: 2.5", PlanViewFormat.ConnectorStyle(2.5));
            Assert.Equal("stroke-width: 4.0", PlanViewFormat.ConnectorStyle(4.0));
        });
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public void CssPixels_UsesADecimalPoint_AndDropsAWholeNumbersFraction(string culture)
    {
        UnderCulture(culture, () =>
        {
            Assert.Equal("150", PlanViewFormat.CssPixels(150));
            Assert.Equal("12.5", PlanViewFormat.CssPixels(12.5));
            Assert.Equal("1234", PlanViewFormat.CssPixels(1234));
        });
    }
}
