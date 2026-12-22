using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace PlanViewer.App.Helpers;

/// <summary>
/// Words for a screen reader that are otherwise only on the screen, such as "Copied!" (#991).
/// </summary>
internal static class ScreenReader
{
    /// <summary>
    /// Says <paramref name="words"/> as the new name of <paramref name="control"/>, a live region.
    /// Avalonia raises no name change for a button whose caption changes, so it is raised here.
    /// Its Windows backend turns a name change of a live region into the event a screen reader
    /// speaks. It does so for a control a screen reader has already met, such as the one that was
    /// pressed.
    /// </summary>
    public static void Say(Control control, string words)
    {
        AutomationProperties.SetName(control, words);
        AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
        ControlAutomationPeer.CreatePeerForElement(control)
            .RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, null, words);
    }

    /// <summary>Gives the control its own name back, with nothing said.</summary>
    public static void Restore(Control control) => control.ClearValue(AutomationProperties.NameProperty);
}
