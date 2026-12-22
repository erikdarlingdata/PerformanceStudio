using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Dialogs;

namespace PlanViewer.Core.Tests;

/// <summary>One line of the Compare Plans pickers (#916).</summary>
public class PlanPickerRowTests
{
    /* The row holds the drop-down list to the box's width through a part of the theme's template,
       and does nothing where it does not find one. A theme that renames the part fails here. */
    [Fact]
    public void TheDropDownListIsHeldToTheBoxThroughTheThemesPopup()
    {
        HeadlessUi.Run(() =>
        {
            var box = new ComboBox { ItemsSource = new[] { "a plan" }, SelectedIndex = 0 };
            var window = new Window { Width = 400, Height = 200, Content = PlanPickerRow.Create("Plan A:", box) };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var list = box.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "PART_Popup");

                box.IsDropDownOpen = true;
                Dispatcher.UIThread.RunJobs();

                Assert.True(box.Bounds.Width > 0, "the box was not laid out");
                Assert.Equal(box.Bounds.Width, list.MaxWidth);
            }
            finally
            {
                box.IsDropDownOpen = false;
                window.Close();
            }
        });
    }
}
