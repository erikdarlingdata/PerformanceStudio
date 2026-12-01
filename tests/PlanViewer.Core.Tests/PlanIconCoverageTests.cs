using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// #744: the parser relabels a Lookup="1" seek to "Key Lookup (Clustered)" / "RID Lookup (Heap)",
/// and the icon lookup by that name found no map entry, so the node got "key_lookup_(clustered)": a
/// broken image on the web and the generic icon on the desktop. Every node of every fixture plan
/// has to name an icon that exists, in the Core resources the desktop loads and in the web copies.
/// </summary>
public sealed class PlanIconCoverageTests
{
    private static IEnumerable<PlanNode> AllNodes(PlanNode node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in AllNodes(child))
                yield return descendant;
    }

    private static string? FindWebIconDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "PlanViewer.Web", "wwwroot", "icons");
            if (Directory.Exists(candidate))
                return candidate;
        }
        return null;
    }

    [Fact]
    public void EveryFixtureNodeNamesAnExistingIcon()
    {
        var coreAssembly = typeof(PlanIconMapper).Assembly;
        var coreIcons = coreAssembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("PlanViewer.Core.Resources.PlanIcons.", StringComparison.Ordinal) && n.EndsWith(".png", StringComparison.Ordinal))
            .Select(n => n["PlanViewer.Core.Resources.PlanIcons.".Length..^".png".Length])
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(coreIcons);

        var webDirectory = FindWebIconDirectory();
        var webIcons = webDirectory == null
            ? null
            : Directory.GetFiles(webDirectory, "*.png").Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.Ordinal);

        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles("Plans", "*.sqlplan", SearchOption.AllDirectories))
        {
            var xml = File.ReadAllText(file).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
            ParsedPlan plan;
            try { plan = ShowPlanParser.Parse(xml); }
            catch { continue; } // a fixture that is meant not to parse has no nodes to check

            foreach (var statement in PlanStatements.EnumerateAll(plan))
            {
                if (statement.RootNode == null)
                    continue;
                foreach (var node in AllNodes(statement.RootNode))
                {
                    if (!coreIcons.Contains(node.IconName))
                        missing.Add($"core: '{node.IconName}' ({node.PhysicalOp}) in {Path.GetFileName(file)}");
                    if (webIcons != null && !webIcons.Contains(node.IconName))
                        missing.Add($"web: '{node.IconName}' ({node.PhysicalOp}) in {Path.GetFileName(file)}");
                }
            }
        }

        Assert.True(missing.Count == 0, "Nodes name an icon with no png:" + Environment.NewLine + string.Join(Environment.NewLine, missing));
    }

    [Theory]
    [InlineData("Key Lookup (Clustered)", "bookmark_lookup")]
    [InlineData("RID Lookup (Heap)", "rid_lookup")]
    public void RelabelledLookupNamesMapToTheirIcons(string physicalOp, string expectedIcon)
    {
        Assert.Equal(expectedIcon, PlanIconMapper.GetIconName(physicalOp));
    }
}
