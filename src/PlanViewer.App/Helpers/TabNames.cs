using System;
using Avalonia.Automation;
using Avalonia.Controls;

namespace PlanViewer.App.Helpers;

/// <summary>
/// Names a tab for a screen reader with what its header reads. Without a name of its own a tab is
/// announced with the text of the first button in what it holds.
/// </summary>
internal static class TabNames
{
    /// <param name="tab">The tab to name.</param>
    /// <param name="header">The header's label. A rename or a save writes it, and the name follows.</param>
    /// <param name="unsaved">Whether the header marks the tab as unsaved, which it does with a dot
    /// that says nothing. The name says it in words.</param>
    /// <returns>Names the tab again, for when the answer to <paramref name="unsaved"/> changes.</returns>
    public static Action Follow(TabItem tab, TextBlock header, Func<bool>? unsaved = null)
    {
        void Name() => AutomationProperties.SetName(tab,
            unsaved?.Invoke() == true ? $"{header.Text}, unsaved" : header.Text);

        header.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty)
                Name();
        };
        Name();
        return Name;
    }
}
