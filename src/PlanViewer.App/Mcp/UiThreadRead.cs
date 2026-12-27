using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Avalonia.Threading;

namespace PlanViewer.App.Mcp;

/// <summary>A read of the UI's state made for a call on another thread.</summary>
internal static class UiThreadRead
{
    /// <summary>
    /// Another wait than the two seconds, for the calls made by whoever sets it and the threads it
    /// starts. A test of the path that goes without needs no real wait, and no other test sees it.
    /// </summary>
    internal static readonly AsyncLocal<TimeSpan?> WaitOverride = new();

    /// <summary>
    /// Runs <paramref name="read"/> on the UI thread. False when the read failed, or when the UI thread
    /// did not answer within two seconds.
    /// </summary>
    internal static bool TryRead<T>(Func<T> read, [MaybeNullWhen(false)] out T value)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            try
            {
                value = read();
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"A read on the UI thread failed: {ex.Message}");
                value = default;
                return false;
            }
        }

        var pending = Dispatcher.UIThread.InvokeAsync(read);
        try
        {
            if (pending.GetTask().Wait(WaitOverride.Value ?? TimeSpan.FromSeconds(2)))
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
