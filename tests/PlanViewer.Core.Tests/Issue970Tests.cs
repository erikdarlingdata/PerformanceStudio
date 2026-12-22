using System.Linq;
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
                typeof(PlanViewer.App.Controls.QuerySessionControl)
                    .GetMethod("SyncZoomDropdown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(session, null);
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
                typeof(SettingsWindow)
                    .GetField("_isDirty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(window, false);
                window.Close();
            }
        });
    }

    private static NumericUpDown Box(SettingsWindow window, string label) =>
        ((Control)window.FindControl<ContentControl>("DetailPanel")!.Content!)
            .GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == label)
            .GetLogicalParent()!.GetLogicalDescendants().OfType<NumericUpDown>().Single();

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
