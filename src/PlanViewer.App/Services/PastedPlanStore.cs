using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace PlanViewer.App.Services;

/// <summary>
/// Keeps pasted plans across a restart (#925): one file per open pasted plan tab under
/// <see cref="AppSettingsService.PastedPlanDirectory"/>, and a <c>plan:&lt;guid&gt;</c> entry on
/// the <c>open_tabs</c> list. A pasted plan is in no file, and closing the app does not ask about
/// it, so it is kept until its tab is closed.
///
/// <para>A plan is written once, when it is pasted. It can be tens of MB, so the write and the
/// delete run off the UI thread, one after the other in the order asked. The list names a plan only
/// after its file is written. <see cref="Flush"/> waits for the queue before the process ends, and
/// gives up after <see cref="FlushLimit"/>. The size cap is the one the app already has for any plan,
/// <see cref="PlanViewer.Core.Services.PlanXml.MaxCharacters"/>: a longer one does not open.</para>
///
/// <para>The folder is not the scratch folder on purpose. A release before #925 skips the
/// <c>plan:</c> entry and never looks here, so its sweep of the scratch folder cannot delete a
/// kept plan.</para>
/// </summary>
internal static class PastedPlanStore
{
    internal const string EntryPrefix = "plan:";

    private const string Extension = ".sqlplan";

    /// <summary>
    /// The last write or delete asked for. Each one starts when the one before it ends. Only the
    /// UI thread asks, so the field has no lock.
    /// </summary>
    private static Task _pending = Task.CompletedTask;

    /// <summary>The longest a close or an update restart waits for the queue, so that a stalled disk cannot hang it.</summary>
    private static readonly TimeSpan FlushLimit = TimeSpan.FromSeconds(5);

    /// <summary>The <c>open_tabs</c> entry for a kept plan.</summary>
    internal static string EntryFor(Guid id) => EntryPrefix + id.ToString("N");

    /// <summary>Whether an <c>open_tabs</c> entry names a kept plan.</summary>
    internal static bool TryParseEntry(string? entry, out Guid id)
    {
        id = default;
        return entry != null
            && entry.StartsWith(EntryPrefix, StringComparison.Ordinal)
            && Guid.TryParse(entry.AsSpan(EntryPrefix.Length), out id);
    }

    /// <summary>Where a kept plan lives on disk.</summary>
    internal static string PathFor(Guid id) =>
        Path.Combine(AppSettingsService.PastedPlanDirectory, id.ToString("N") + Extension);

    /// <summary>Writes a pasted plan in the background. The task's result is whether it reached disk.</summary>
    /// <param name="written">Called off the UI thread once the file is there.</param>
    internal static Task<bool> Write(Guid id, string xml, Action? written = null)
    {
        // Read on the caller's thread: the test host can move the folder under a queued write.
        var directory = AppSettingsService.PastedPlanDirectory;
        var path = PathFor(id);
        var write = Queue(() =>
        {
            ScratchBufferStore.EnsurePrivateDirectory(directory);
            AtomicFile.WriteAllText(path, xml, ownerOnly: true);
        });

        // Part of the queue, so that a Flush that returns has seen the call made.
        if (written != null)
        {
            _pending = write.ContinueWith(
                done =>
                {
                    if (done.Result)
                        written();
                },
                TaskScheduler.Default);
        }

        return write;
    }

    /// <summary>Deletes a kept plan, after any write of it that is still running.</summary>
    internal static void Delete(Guid id)
    {
        var path = PathFor(id);
        Queue(() => ScratchBufferStore.DeleteKept(path));
    }

    /// <summary>
    /// Waits until every write and delete asked for is done, for <see cref="FlushLimit"/> at the
    /// most. False when it gave up. The plan still being written is then not on the list. If its
    /// file is complete, the next start opens it, and an unfinished one is swept.
    /// </summary>
    internal static bool Flush() => _pending.Wait(FlushLimit);

    /// <summary>Holds the queue until <paramref name="gate"/> completes, so a test can look between a paste and its write.</summary>
    internal static void HoldQueueForTests(Task gate) => Queue(gate.Wait);

    /// <summary>The kept plans on disk, for the ones the saved tab list does not name (#813).</summary>
    internal static List<Guid> List() => ScratchBufferStore.ListIds(AppSettingsService.PastedPlanDirectory, Extension);

    /// <summary>Deletes the plans the user has seen and no tab has referred to for the whole grace period.</summary>
    internal static void SweepAllExcept(IReadOnlyCollection<Guid> referenced) =>
        ScratchBufferStore.Sweep(AppSettingsService.PastedPlanDirectory, Extension, referenced);

    private static Task<bool> Queue(Action work)
    {
        var done = _pending.ContinueWith(
            _ =>
            {
                try
                {
                    work();
                    return true;
                }
                catch
                {
                    // Best-effort, as for the scratch buffers: keeping a plan must never end the app.
                    return false;
                }
            },
            TaskScheduler.Default);
        _pending = done;
        return done;
    }
}
