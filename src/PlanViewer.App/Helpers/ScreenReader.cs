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
    /// speaks. So say it on a control a screen reader has already met, such as the one that was
    /// used.
    /// </summary>
    public static void Say(Control control, string words)
    {
        AutomationProperties.SetName(control, words);
        AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
        ControlAutomationPeer.CreatePeerForElement(control)
            .RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, null, words);
    }

    /// <summary>Gives the control its own name back and ends the live region, with nothing
    /// said.</summary>
    /// <param name="name">The name the control had of its own, when it had one.</param>
    public static void Restore(Control control, string? name = null)
    {
        // The live setting first: the name then changes back on a control that is not listened to.
        control.ClearValue(AutomationProperties.LiveSettingProperty);
        if (name == null)
            control.ClearValue(AutomationProperties.NameProperty);
        else
            AutomationProperties.SetName(control, name);
    }
}
