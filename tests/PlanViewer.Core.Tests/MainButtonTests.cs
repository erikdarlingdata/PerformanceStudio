using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The filled button, which marks the one main action of a window, and the other changes made with
/// it: the Compare Plans pickers without their instruction line and Settings' plain headings.
/// </summary>
public class MainButtonTests
{
    [Fact]
    public void TheFilledButtonStaysAccentInEveryStateAndItsTextCanBeRead() => HeadlessUi.Run(() =>
    {
        var button = new Button
        {
            Content = "Connect",
            Theme = Theme("AppPrimaryButton"),
            Margin = new Thickness(20),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var window = new Window { Width = 300, Height = 200, Content = button };
        window.Show();
        try
        {
            Settle();
            var border = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Border");
            var text = button.GetVisualDescendants().OfType<TextBlock>().Single();
            var gap = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_FocusGap");
            Assert.Equal(FontWeight.SemiBold, text.FontWeight);
            Assert.False(gap.IsVisible);

            Color Ground() => ((ISolidColorBrush)border.Background!).Color;

            void TextCanBeRead()
            {
                var label = ((ISolidColorBrush)text.Foreground!).Color;
                var contrast = Contrast(label, Ground());
                Assert.True(contrast >= 4.5, $"label {label} on {Ground()} is {contrast:F1} to 1");
            }

            Assert.Equal(Token("AccentBrush"), Ground());
            TextCanBeRead();

            // The keyboard's ring is not the ground's colour, and lighting it moves nothing.
            var width = button.Bounds.Width;
            button.Focus(NavigationMethod.Tab);
            Settle();
            Assert.Equal(Token("ForegroundBrush"), ((ISolidColorBrush)border.BorderBrush!).Color);
            Assert.Equal(width, button.Bounds.Width);

            // A dark line between the ring and the ground, just inside the ring's 2 pixels.
            Assert.True(gap.IsVisible);
            Assert.Equal(new Thickness(1), gap.BorderThickness);
            Assert.Equal(border.BorderThickness.Left, gap.Bounds.X - border.Bounds.X);
            var dark = ((ISolidColorBrush)gap.BorderBrush!).Color;
            Assert.True(Contrast(Token("ForegroundBrush"), dark) >= 3);
            Assert.True(Contrast(Token("AccentBrush"), dark) >= 3);

            var middle = button.TranslatePoint(
                new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseMove(middle);
            Settle();
            Assert.True(button.IsPointerOver);
            Assert.NotEqual(Token("SurfaceHoverBrush"), Ground());
            Assert.Equal(Token("AccentHoverBrush"), Ground());
            TextCanBeRead();

            window.MouseDown(middle, MouseButton.Left);
            Settle();
            Assert.Equal(Token("AccentPressedBrush"), Ground());
            TextCanBeRead();
            window.MouseUp(middle, MouseButton.Left);
            window.MouseMove(new Point(290, 190));
            Settle();

            // Disabled, it reads as any other disabled button does.
            var plain = new Button { Content = "Connect", Theme = Theme("AppButton"), IsEnabled = false };
            var plainWindow = new Window { Width = 300, Height = 200, Content = plain };
            plainWindow.Show();
            button.IsEnabled = false;
            Settle();
            var plainBorder = plain.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Border");
            var plainText = plain.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal(0.4, button.Opacity);
            Assert.False(gap.IsVisible);
            Assert.Equal(((ISolidColorBrush)plainBorder.Background!).Color, Ground());
            Assert.Equal(
                ((ISolidColorBrush)plainBorder.BorderBrush!).Color, ((ISolidColorBrush)border.BorderBrush!).Color);
            Assert.Equal(
                ((ISolidColorBrush)plainText.Foreground!).Color, ((ISolidColorBrush)text.Foreground!).Color);
            plainWindow.Close();
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void EachDialogHasOneFilledButtonAndADestructiveQuestionHasNone() => HeadlessUi.Run(() =>
    {
        var owner = new Window();
        owner.Show();
        var connection = new ConnectionDialog(new InMemoryCredentialService(), new ConnectionStore());
        var settings = new SettingsWindow(new AppSettings());
        try
        {
            connection.Show();
            settings.Show();
            Settle();

            Assert.Equal(["Connect"], Filled(connection));

            var sections = settings.FindControl<ListBox>("SectionList")!;
            for (var section = 0; section < sections.ItemCount; section++)
            {
                sections.SelectedIndex = section;
                Settle();
                Assert.Equal(["Save Settings"], Filled(settings));
            }

            Assert.Equal(["OK"], FilledIn(owner, () => ConfirmationDialog.ShowAsync(owner, "Title", "Message")));
            Assert.Empty(FilledIn(owner,
                () => ConfirmationDialog.ShowAsync(owner, "Title", "Message", "Replace", destructive: true)));
            Assert.Equal(["Save"], FilledIn(owner, () => UnsavedChangesDialog.ShowAsync(owner, "a tab")));
        }
        finally
        {
            connection.Close();
            settings.Close();
            owner.Close();
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public void ADialogsQuestionIsAsTallAsWhatItHolds(int times) => HeadlessUi.Run(() =>
    {
        var owner = new Window();
        owner.Show();
        var text = string.Join(" ", Enumerable.Repeat("This message goes on.", times));
        try
        {
            FitsItsContent(owner, () => ConfirmationDialog.ShowAsync(owner, "Title", text));
            FitsItsContent(owner, () => UnsavedChangesDialog.ShowAsync(owner, text));
        }
        finally
        {
            owner.Close();
        }
    });

    [Fact]
    public void SettingsOwnQuestionIsAsTallAsWhatItHolds() => HeadlessUi.Run(() =>
    {
        var settings = new SettingsWindow(AppSettingsService.Load());
        settings.Show();
        try
        {
            FitsItsContent(settings, () => (Task)typeof(SettingsWindow)
                .GetMethod("ShowDiscardDialog", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(settings, null)!);
        }
        finally
        {
            settings.Close();
        }
    });

    /// <summary>A long message stops at a height, scrolls, and can be made taller by hand.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(200, true)]
    public void AMessageIsAsTallAsWhatItHoldsUpToALimit(int times, bool scrolls) => HeadlessUi.Run(() =>
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var text = new TextBlock
            {
                Text = string.Join(" ", Enumerable.Repeat("This message goes on.", times)),
                TextWrapping = TextWrapping.Wrap,
            };
            var dialog = new Window { Width = 450 };
            PlanViewer.App.Helpers.DialogKeys.SetMessage(dialog, owner, text);
            _ = dialog.ShowDialog(owner);
            Settle();

            var scroller = dialog.GetLogicalDescendants().OfType<ScrollViewer>().Single();
            Assert.Equal(scrolls, scroller.Extent.Height > scroller.Viewport.Height + 1);
            if (scrolls)
                Assert.Equal(480, dialog.ClientSize.Height, 1.0);
            else
                AssertFitsItsContent(dialog);

            dialog.Height = 700;
            Settle();
            Assert.Equal(700, dialog.ClientSize.Height, 1.0);
            dialog.Close();
        }
        finally
        {
            owner.Close();
        }
    });

    [Fact]
    public void BothAboutButtonsAreTheAppsButton() => HeadlessUi.Run(() =>
    {
        var about = new AboutWindow();
        about.Show();
        try
        {
            Settle();
            var buttons = about.GetLogicalDescendants().OfType<Button>().ToList();
            Assert.Equal(2, buttons.Count);
            Assert.All(buttons, b => Assert.Same(Theme("AppButton"), b.Theme));
        }
        finally
        {
            about.Close();
        }
    });

    [Fact]
    public void TheViewersSectionHeadingsHaveATokenOfTheirOwn() => HeadlessUi.Run(() =>
        Assert.Same(
            Application.Current!.FindResource("SectionHeaderBrush"),
            typeof(PlanViewerControl)
                .GetField("SectionHeaderBrush", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)));

    [Fact]
    public void TheQueryStoreGridFillsOnlyFetch() => HeadlessUi.Run(() =>
    {
        var grid = new QueryStoreGridControl(
            new ServerConnection { ServerName = "tcp:127.0.0.1,1", DisplayName = "unit test" },
            new InMemoryCredentialService(), new ServerUtcOffset(), initialDatabase: "A", databases: ["A"]);
        typeof(QueryStoreGridControl)
            .GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(grid, "this is not a connection string");

        Assert.Equal(["Fetch"], Filled(grid));
    });

    [Fact]
    public void BothComparePlansPickersFillCompareAndSayNothingTheTitleSays() => HeadlessUi.Run(() =>
    {
        var (window, session) = SessionHarness.NewSession();
        try
        {
            SessionHarness.OpenPlanDocuments(session);
            window.LoadPlanFile(Path.Combine(AppContext.BaseDirectory, "Plans", "row_goal_plan.sqlplan"));
            window.LoadPlanFile(Path.Combine(AppContext.BaseDirectory, "Plans", "key_lookup_plan.sqlplan"));
            window.MainTabControl.SelectedItem = window.MainTabControl.Items.OfType<TabItem>()
                .Single(t => ReferenceEquals(t.Content, session));
            Settle();

            // The main window's toolbars are strips of equal buttons.
            Assert.Empty(Filled(window));

            window.ShowCompareDialog();
            typeof(QuerySessionControl)
                .GetMethod("ShowComparePickerDialog", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(session, [session.GetPlanTabs().Concat(session.GetPlanTabs()).ToList()]);
            Settle();

            var pickers = window.OwnedWindows.ToList();
            Assert.Equal(2, pickers.Count);
            foreach (var picker in pickers)
            {
                Assert.Equal(["Compare Plans"], Filled(picker));
                Assert.DoesNotContain(picker.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text?.StartsWith("Select two plans", StringComparison.Ordinal) == true);
                AssertFitsItsContent(picker);
                picker.Close();
            }
        }
        finally
        {
            // The plan files are in the saved tab list, and the next test's window would reopen them.
            ChromeTestCleanup.PutAway(window);
        }
    });

    [Fact]
    public void BothRunReproQuestionsFillRunQuery() => HeadlessUi.Run(() =>
    {
        var (window, session) = SessionHarness.NewSession();
        try
        {
            Assert.Equal(["Run Query"], FilledIn(window, () => window.AskBeforeRunRepro("server", "SELECT 1;")));
            Assert.Equal(["Run Query"], FilledIn(window, () => (Task)typeof(QuerySessionControl)
                .GetMethod("ShowConfirmationDialog", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(session,
                    [ConfirmationDialog.RunReproTitle, "Run it?", ConfirmationDialog.RunReproButton, false])!));
        }
        finally
        {
            ChromeTestCleanup.PutAway(window);
        }
    });

    [Fact]
    public void ASettingsHeadingIsPlainTextInLineWithWhatFollowsIt() => HeadlessUi.Run(() =>
    {
        var settings = new SettingsWindow(new AppSettings());
        settings.Show();
        try
        {
            settings.FindControl<ListBox>("SectionList")!.SelectedIndex = 3;
            Settle();

            var texts = ((Control)settings.FindControl<ContentControl>("DetailPanel")!.Content!)
                .GetLogicalDescendants().OfType<TextBlock>().ToList();
            var heading = texts.Single(t => t.Text == "MCP Server");
            var description = texts.Single(
                t => t.Text?.StartsWith("Lets an AI assistant", StringComparison.Ordinal) == true);

            // One panel and one left edge: no bar with a ground and a padding of its own.
            Assert.Same(description.Parent, heading.Parent);
            Assert.Equal(description.Bounds.X, heading.Bounds.X);
            Assert.Equal(
                ((ISolidColorBrush)description.Foreground!).Color, ((ISolidColorBrush)heading.Foreground!).Color);
        }
        finally
        {
            settings.Close();
        }
    });

    /// <summary>The captions of the filled buttons under <paramref name="root"/>.</summary>
    private static string[] Filled(ILogical root)
    {
        var filled = Theme("AppPrimaryButton");
        return root.GetLogicalDescendants().OfType<Button>()
            .Concat((root as Visual)?.GetVisualDescendants().OfType<Button>() ?? [])
            .Distinct()
            .Where(b => ReferenceEquals(b.Theme, filled))
            .Select(b => (string)b.Content!)
            .ToArray();
    }

    /// <summary>The same for the dialog that <paramref name="ask"/> opens over <paramref name="owner"/>.</summary>
    private static string[] FilledIn(Window owner, Func<Task> ask)
    {
        var answer = ask();
        Settle();
        var dialog = owner.OwnedWindows.Single();
        var filled = Filled(dialog);
        dialog.Close();
        Settle();
        Assert.True(answer.IsCompleted);
        return filled;
    }

    private static void FitsItsContent(Window owner, Func<Task> ask)
    {
        var answer = ask();
        Settle();
        var dialog = owner.OwnedWindows.Single();
        AssertFitsItsContent(dialog);
        dialog.Close();
        Settle();
        Assert.True(answer.IsCompleted);
    }

    /// <summary>No empty strip under the buttons, nothing cut off, and no resizing to less than that.</summary>
    private static void AssertFitsItsContent(Window dialog)
    {
        var content = (Control)dialog.Content!;
        var needed = content.DesiredSize.Height;
        Assert.True(Math.Abs(dialog.ClientSize.Height - needed) <= 1,
            $"{dialog.Title} is {dialog.ClientSize.Height:0.#} tall for {needed:0.#} of content");
        Assert.True(dialog.CanResize);
        Assert.Equal(dialog.ClientSize.Height, dialog.MinHeight);
    }

    private static ControlTheme Theme(string key) => (ControlTheme)Application.Current!.FindResource(key)!;

    private static Color Token(string key) => ((ISolidColorBrush)Application.Current!.FindResource(key)!).Color;

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            var c = value / 255d;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        static double Luminance(Color c) =>
            0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

        var (first, second) = (Luminance(a), Luminance(b));
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
