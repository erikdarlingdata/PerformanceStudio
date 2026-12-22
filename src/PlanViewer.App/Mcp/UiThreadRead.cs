using System;

namespace PlanViewer.App.Mcp;

/// <summary>A read of the UI's state made for a call on another thread.</summary>
internal static class UiThreadRead
{
    /// <summary>
    /// How long such a call waits for the UI thread before it goes without. Settable so a test of
    /// that path needs no real wait.
    /// </summary>
    internal static TimeSpan Wait = TimeSpan.FromSeconds(2);
}
