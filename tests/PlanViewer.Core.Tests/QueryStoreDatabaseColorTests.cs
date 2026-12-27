using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Overview's database colours (#911): twenty that differ, so that "Number of top databases"
/// above eight names no two databases alike, and a saved list that only repeated the first eight
/// gets the new ones.
/// </summary>
[Collection("SettingsFileStore serial")]
public class QueryStoreDatabaseColorTests
{
    private static readonly string[] FirstEight =
    [
        "#3987E5", "#199E70", "#C98500", "#008300",
        "#9085E9", "#E66767", "#D55181", "#D95926",
    ];

    [Fact]
    public void TheDefaultsAreTwentyColoursThatCanBeToldApart()
    {
        var colours = AppSettingsService.DefaultTopDbColors.Select(Color.Parse).ToList();

        Assert.Equal(20, colours.Count);
        Assert.Equal(FirstEight, AppSettingsService.DefaultTopDbColors.Take(8));

        for (var i = 0; i < colours.Count; i++)
        {
            for (var j = i + 1; j < colours.Count; j++)
            {
                // The first eight are kept as they are. A pair with one of the other twelve differs more.
                var floor = j < 8 ? 35 : 45;
                Assert.True(Distance(colours[i], colours[j]) > floor, $"#{i + 1} and #{j + 1} look alike");
            }

            Assert.True(Distance(colours[i], Color.Parse("#555555")) > 80, $"#{i + 1} is near the grey of Others");
            Assert.True(Contrast(colours[i], Color.Parse("#22252D")) >= 3, $"#{i + 1} is faint on the card");
        }
    }

    /// <summary>
    /// The Overview draws database colours beside wait colours, and the one added for #920 reads as
    /// neither: it is over 120 in RGB from every other colour of both.
    /// </summary>
    [Fact]
    public void TheNineteenthColourIsClearOfTheWaitColours()
    {
        HeadlessUi.Run(() =>
        {
            var nineteenth = Color.Parse(AppSettingsService.DefaultTopDbColors[18]);
            foreach (var other in AppSettingsService.DefaultTopDbColors.Where((_, i) => i != 18))
                Assert.True(Distance(nineteenth, Color.Parse(other)) > 120, $"near {other}");

            string[] waits =
            [
                "Unknown", "CPU", "Worker Thread", "Lock", "Latch", "Buffer Latch", "Buffer IO", "Compilation",
                "SQL CLR", "Mirroring", "Transaction", "Preemptive", "Service Broker", "Tran Log IO",
                "Network IO", "Parallelism", "Memory", "Tracing", "Full Text Search", "Other Disk IO",
                "Replication", "Log Rate Governor", "Others",
            ];

            foreach (var wait in waits)
            {
                Assert.True(Application.Current!.TryGetResource($"WaitCategory.{wait}", null, out var brush), wait);
                Assert.True(Distance(nineteenth, ((ISolidColorBrush)brush!).Color) > 120, $"near {wait}");
            }
        });
    }

    [Fact]
    public void ASavedListWithTheRetiredNineteenthColourGetsTheNewOne()
    {
        var defaults = AppSettingsService.DefaultTopDbColors;
        var saved = defaults.ToList();
        saved[18] = "#fcae9c";
        Assert.Equal(defaults, LoadSavedColours(saved));

        // In another slot it was the user's choice.
        saved = defaults.ToList();
        saved[9] = "#FCAE9C";
        Assert.Equal(saved, LoadSavedColours(saved));
    }

    [Fact]
    public void ASavedListThatRepeatedTheFirstEightGetsTheNewColoursAndKeepsChosenOnes()
    {
        // What the Settings window wrote for twelve databases, with the tenth colour then chosen by the user.
        var saved = FirstEight.Concat(["#3987E5", "#123456", "#c98500", "#008300"]).ToList();

        var loaded = LoadSavedColours(saved);

        Assert.Equal(12, loaded.Count);
        Assert.Equal(FirstEight, loaded.Take(8));
        Assert.Equal(AppSettingsService.DefaultTopDbColors[8], loaded[8]);
        Assert.Equal("#123456", loaded[9]);
        Assert.Equal(AppSettingsService.DefaultTopDbColors[10], loaded[10]);
        Assert.Equal(AppSettingsService.DefaultTopDbColors[11], loaded[11]);
        Assert.Equal(12, loaded.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void ARepeatedColourTakesADefaultThatIsNotInTheListYet()
    {
        // Slot 9 repeats the first colour, and the user chose slot 9's own default for slot 10.
        var defaults = AppSettingsService.DefaultTopDbColors;
        var saved = FirstEight.Concat(["#3987E5", defaults[8].ToLowerInvariant()]).ToList();

        var loaded = LoadSavedColours(saved);

        Assert.Equal(defaults[9], loaded[8]);
        Assert.Equal(defaults[8], loaded[9], ignoreCase: true);
        Assert.Equal(10, loaded.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    private static List<string> LoadSavedColours(List<string> colours)
    {
        var path = AppSettingsService.SettingsFilePath;
        var before = File.Exists(path) ? File.ReadAllText(path) : null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(
                new Dictionary<string, object> { ["multi_qs_top_db_colors"] = colours }));
            AppSettingsService.Invalidate();
            return AppSettingsService.Load().MultiQsTopDbColors.ToList();
        }
        finally
        {
            if (before == null)
                File.Delete(path);
            else
                File.WriteAllText(path, before);
            AppSettingsService.Invalidate();
        }
    }

    private static double Distance(Color a, Color b) =>
        Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));

    private static double Contrast(Color a, Color b)
    {
        static double Linear(byte c) => c / 255.0 <= 0.04045 ? c / 255.0 / 12.92 : Math.Pow((c / 255.0 + 0.055) / 1.055, 2.4);
        static double Luminance(Color c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

        var (high, low) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (high + 0.05) / (low + 0.05);
    }
}
