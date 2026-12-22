using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Threading;

namespace PlanViewer.App.Mcp;

/// <summary>A read of the UI's state made for a call on another thread.</summary>
internal static class UiThreadRead
{
    /// <summary>
    /// How long such a call waits for the UI thread before it goes without. Settable so a test of
    /// that path needs no real wait.
    /// </summary>
    internal static TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs <paramref name="read"/> on the UI thread. False when the UI thread did not answer within
    /// <see cref="Wait"/> or the read failed there.
    /// </summary>
    internal static bool TryRead<T>(Func<T> read, [MaybeNullWhen(false)] out T value)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            value = read();
            return true;
        }

        var pending = Dispatcher.UIThread.InvokeAsync(read);
        try
        {
            if (pending.GetTask().Wait(Wait))
            {
                value = pending.Result;
                return true;
            }
        }
        catch (AggregateException ex)
        {
            Debug.WriteLine($"A read on the UI thread failed: {ex.InnerException?.Message}");
        }

        value = default;
        return false;
    }
}
