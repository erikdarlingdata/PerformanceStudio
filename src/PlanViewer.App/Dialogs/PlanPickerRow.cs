using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace PlanViewer.App.Dialogs;

/// <summary>
/// One "Plan A: [box]" line of the two Compare Plans pickers. The box takes the width the dialog
/// leaves it, a name too long for that ends in an ellipsis, and the whole name is in a tooltip.
/// </summary>
internal static class PlanPickerRow
{
    public static Control Create(string caption, ComboBox box)
    {
        box.HorizontalAlignment = HorizontalAlignment.Stretch;
        box.Margin = new Avalonia.Thickness(8, 0, 0, 0);
        box.ItemTemplate = new FuncDataTemplate<string>((name, _) =>
        {
            var text = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(text, name);
            return text;
        });

        ToolTip.SetTip(box, box.SelectedItem);
        box.SelectionChanged += (_, _) => ToolTip.SetTip(box, box.SelectedItem);

        var label = new TextBlock { Text = caption, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        Grid.SetColumn(box, 1);

        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("55,*"),
            Children = { label, box }
        };
    }
}
