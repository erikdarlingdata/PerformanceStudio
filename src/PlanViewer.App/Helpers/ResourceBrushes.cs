using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PlanViewer.App.Helpers;

internal static class ResourceBrushes
{
    /// <summary>
    /// Gives a control the brush of a resource, for a colour that says a state.
    ///
    /// <para>Not <c>control.Foreground = brush</c>: a <c>DynamicResource</c> in the XAML stays
    /// subscribed under a value set that way, and writes its own brush back when the control moves
    /// to another window (#962). This takes the XAML's place, so the move reads this resource.</para>
    /// </summary>
    internal static void BindBrush(this Control control, StyledProperty<IBrush?> property, string key) =>
        control.Bind(property, control.GetResourceObservable(key));
}
