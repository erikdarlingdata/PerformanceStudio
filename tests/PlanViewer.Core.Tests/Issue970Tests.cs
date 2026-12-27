using System.Globalization;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading; // Dispatcher.UIThread.RunJobs, see HeadlessUi's class doc for why
using Avalonia.VisualTree;
using PlanViewer.App;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>#970: the number boxes and Tab order in Settings, and Compare Plans' first pick.</summary>
[Collection("SettingsFileStore serial")]
public class Issue970Tests
{
    [Theory]
    [InlineData("500", 200)]
    [InlineData("0", 1)]
    public void ANumberPastALimitBecomesTheLimitAndSaysSo(string typed, int kept)
    {
        WithSettings(window =>
        {
            var box = Box(window, "Top elements limit");
            var note = Note(box);
            Assert.False(note.IsVisible);

            Type(window, box, typed);
            window.FindControl<Button>("CancelButton")!.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(kept, box.Value);
            Assert.Equal(kept.ToString(), box.Text);
            Assert.True(note.IsVisible);
            Assert.Equal("Limit: 1 to 200", note.Text);
        });
    }

    /// <summary>The digits typed before a letter are not a value of their own.</summary>
    [Fact]
    public void TextThatIsNotANumberLeavesTheValueAsItWas()
    {
        WithSettings(window =>
        {
            var box = Box(window, "Top elements limit");
            var before = box.Value;

            Type(window, box, "12x");
            window.FindControl<Button>("CancelButton")!.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(before, box.Value);
            Assert.True(Note(box).IsVisible);
        });
    }

    /// <summary>
    /// A group separator counts only where the culture puts it, and the digits before a refused one
    /// are not the number.
    /// </summary>
    [Theory]
    [InlineData("en-US", "8,080", 8080)]
    [InlineData("de-DE", "8.080", 8080)]
    [InlineData("en-US", "80,80", null)]
    [InlineData("de-DE", "8080.5", null)]
    [InlineData("en-US", "8080.5", null)]
    [InlineData("de-DE", "8080,5", null)]
    public void AGroupedPortIsReadAsItsCultureWritesIt(string culture, string typed, int? port)
    {
        WithSettings(window =>
        {
            var before = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo(culture, useUserOverride: false);
                var box = Port(window);
                box.NumberFormat = CultureInfo.CurrentCulture.NumberFormat;
                var old = (int)Field(window, "_mcpPort");

                Type(window, box, typed);
                window.FindControl<Button>("CancelButton")!.Focus();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(port ?? old, box.Value);
                Assert.Equal(port ?? old, (int)Field(window, "_mcpPort"));
                Assert.Equal(port is null, Note(box).IsVisible);
            }
            finally { CultureInfo.CurrentCulture = before; }
        });
    }

    [Fact]
    public void ACorrectedTypoSetsTheNumberTheBoxShows()
    {
        WithSettings(window =>
        {
            var box = Box(window, "Top elements limit");
            var before = (int)box.Value!.Value;

            AppSettings? saved = null;
            window.SettingsSaved += s => saved = s;

            Type(window, box, "12x");
            Assert.Equal(before, Draft(window).QueryStoreTopLimit);

            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("12", box.Text);
            Assert.False(Note(box).IsVisible);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(12, saved?.QueryStoreTopLimit);
        });
    }

    [Fact]
    public void ALetterTypedAndLeftIsNotAChange()
    {
        WithSettings(window =>
        {
            var box = Box(window, "Top elements limit");

            Type(window, box, "x");
            window.FindControl<Button>("CancelButton")!.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.False((bool)Field(window, "_isDirty"));
        });
    }

    /// <summary>The first digits of 8080 are below the port's minimum, and are not the port.</summary>
    [Fact]
    public void TheDigitsBeforeANumberAreNotSetAndNotComplainedAbout()
    {
        WithSettings(window =>
        {
            var box = Port(window);
            var before = (int)Field(window, "_mcpPort");

            Type(window, box, "808");
            Assert.False(Note(box).IsVisible);
            Assert.Equal(before, (int)Field(window, "_mcpPort"));

            window.KeyTextInput("0");
            Dispatcher.UIThread.RunJobs();
            Assert.False(Note(box).IsVisible);
            Assert.Equal(8080, (int)Field(window, "_mcpPort"));
        });
    }

    [Fact]
    public void ANumberBelowTheMinimumBecomesItOnLeaving()
    {
        WithSettings(window =>
        {
            var box = Port(window);

            Type(window, box, "80");
            window.FindControl<Button>("CancelButton")!.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("1024", box.Text);
            Assert.Equal(1024, (int)Field(window, "_mcpPort"));
            Assert.True(Note(box).IsVisible);
        });
    }

    [Fact]
    public void EnterOnANumberBelowTheMinimumShowsWhatWillBeSaved()
    {
        WithSettings(window =>
        {
            var box = Port(window);

            Type(window, box, "80");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsVisible, "Enter saved a number the box had not shown");
            Assert.Equal("1024", box.Text);
            Assert.Equal(1024, (int)Field(window, "_mcpPort"));
            Assert.True(Note(box).IsVisible);
        });
    }

    [Fact]
    public void TheSecondEnterSavesTheNumberShown()
    {
        WithSettings(window =>
        {
            AppSettings? saved = null;
            window.SettingsSaved += s => saved = s;
            var box = Box(window, "Number of top databases");

            Type(window, box, "1");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(saved);
            Assert.Equal("2", box.Text);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, saved?.MultiQsTopDbCount);
        });
    }

    /// <summary>A pasted number longer than a decimal holds is past the limit like any other.</summary>
    [Fact]
    public void ANumberTooLongForADecimalBecomesTheLimit()
    {
        WithSettings(window =>
        {
            var box = Box(window, "Top elements limit");
            var inner = box.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.True(inner.Focus());

            inner.Text = new string('9', 30);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(200, Draft(window).QueryStoreTopLimit);

            window.FindControl<Button>("CancelButton")!.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("200", box.Text);
        });
    }

    [Fact]
    public void TheFirstTabGoesToTheFirstSetting()
    {
        WithSettings(window =>
        {
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            var focused = (Control)window.FocusManager!.GetFocusedElement()!;
            var first = Box(window, "Default history length (days)");
            Assert.True(focused == first || first.IsVisualAncestorOf(focused), $"Tab went to {focused}");
        });
    }

    [Fact]
    public void ComparePlansOpenedFromAPlanTabPicksThatPlanFirst()
    {
        HeadlessUi.Run(() =>
        {
            var window = new MainWindow();
            window.Show();
            try
            {
                foreach (var name in new[] { "row_goal_plan.sqlplan", "key_lookup_plan.sqlplan", "case_predicate_plan.sqlplan" })
                    window.LoadPlanFile(System.IO.Path.Combine(System.AppContext.BaseDirectory, "Plans", name));
                var plans = window.CollectAllPlanTabs();
                Assert.Equal(3, plans.Count);

                window.ShowCompareDialog(plans[2].viewer);
                Dispatcher.UIThread.RunJobs();

                var dialog = Assert.Single(window.OwnedWindows);
                var picked = dialog.GetLogicalDescendants().OfType<ComboBox>().Select(c => c.SelectedIndex);
                Assert.Equal([2, 0], picked);
                dialog.Close();
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(PhysicalKey.ArrowDown, true)]
    [InlineData(PhysicalKey.ArrowUp, false)]
    public void AnArrowOnTheZoomBoxStartsFromTheEditorsSize(PhysicalKey key, bool larger)
    {
        HeadlessUi.Run(() =>
        {
            var (window, session) = SessionHarness.NewSession();
            try
            {
                var editor = session.FindControl<AvaloniaEdit.TextEditor>("QueryEditor")!;
                var zoom = session.FindControl<ComboBox>("ZoomBox")!;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                editor.FontSize = 15;
                var sync = typeof(PlanViewer.App.Controls.QuerySessionControl)
                    .GetMethod("SyncZoomDropdown", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(sync != null, "QuerySessionControl has no method SyncZoomDropdown");
                sync!.Invoke(session, null);
                Assert.Equal(-1, zoom.SelectedIndex);
                Assert.True(zoom.Focus());

                window.KeyPressQwerty(key, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();

                var sizes = zoom.Items.OfType<ComboBoxItem>().Select(i => int.Parse((string)i.Tag!)).ToList();
                var expected = larger ? sizes.First(s => s > 15) : sizes.Last(s => s < 15);
                Assert.Equal(expected, editor.FontSize);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void WithSettings(System.Action<SettingsWindow> body)
    {
        HeadlessUi.Run(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            try
            {
                body(window);
            }
            finally
            {
                // Closing an edited window asks first; this one is thrown away.
                PrivateField("_isDirty").SetValue(window, false);
                window.Close();
            }
        });
    }

    private static NumericUpDown Box(SettingsWindow window, string label) =>
        ((Control)window.FindControl<ContentControl>("DetailPanel")!.Content!)
            .GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == label)
            .GetLogicalParent()!.GetLogicalDescendants().OfType<NumericUpDown>().Single();

    private static NumericUpDown Port(SettingsWindow window)
    {
        window.FindControl<ListBox>("SectionList")!.SelectedIndex = 3;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return Box(window, "Port");
    }

    private static object Field(SettingsWindow window, string name) => PrivateField(name).GetValue(window)!;

    private static FieldInfo PrivateField(string name)
    {
        var field = typeof(SettingsWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(field != null, $"SettingsWindow has no field {name}");
        return field!;
    }

    /// <summary>The settings as a Save would write them now.</summary>
    private static AppSettings Draft(SettingsWindow window) => (AppSettings)Field(window, "_settings");

    private static TextBlock Note(NumericUpDown box) =>
        box.GetLogicalParent()!.GetLogicalChildren().OfType<TextBlock>().Single();

    /// <summary>Types over the box's whole text, a character at a time, as a keyboard does.</summary>
    private static void Type(Window window, NumericUpDown box, string text)
    {
        var inner = box.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.True(inner.Focus());
        inner.SelectAll();
        foreach (var c in text)
        {
            window.KeyTextInput(c.ToString());
            Dispatcher.UIThread.RunJobs();
        }
    }
}
